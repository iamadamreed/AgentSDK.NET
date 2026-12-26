using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Shared listener socket, accept loop, and graceful <see cref="IAsyncDisposable"/> teardown
/// for loopback TCP and owner-only <c>AF_UNIX</c> servers.
/// </summary>
internal sealed class LoopbackSocketServer : IAsyncDisposable
{
    private static readonly TimeSpan s_clientDrainGrace = TimeSpan.FromSeconds(2);

    private readonly Socket _listener;
    private readonly bool _ownsUnixSocketFile;
    private readonly Func<Socket, CancellationToken, Task> _clientHandler;
    private readonly SemaphoreSlim _connectionSlots;
    private readonly ConcurrentDictionary<Task, byte> _activeClients = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _acceptLoopTask;
    private int _disposed;

    private LoopbackSocketServer(
        Socket listener,
        Uri proxyUri,
        string? unixSocketPath,
        int port,
        bool ownsUnixSocketFile,
        Func<Socket, CancellationToken, Task> clientHandler,
        int maxConcurrentConnections)
    {
        _listener = listener;
        ProxyUri = proxyUri;
        UnixSocketPath = unixSocketPath;
        Port = port;
        _ownsUnixSocketFile = ownsUnixSocketFile;
        _clientHandler = clientHandler;
        int capacity = Math.Max(1, maxConcurrentConnections);
        _connectionSlots = new SemaphoreSlim(capacity, capacity);
        _acceptLoopTask = BackgroundTaskRunner.RunDetached(() => AcceptLoopAsync(_shutdownCts.Token));
    }

    internal Uri ProxyUri { get; }

    internal string? UnixSocketPath { get; }

    internal int Port { get; }

    internal static LoopbackSocketServer StartTcpLoopback(
        Func<Socket, CancellationToken, Task> clientHandler,
        int backlog = 64)
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(backlog);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
            Uri uri = new($"http://{IPAddress.Loopback}:{port}/");
            return new LoopbackSocketServer(
                listener,
                uri,
                unixSocketPath: null,
                port,
                ownsUnixSocketFile: false,
                clientHandler,
                backlog);
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    internal static LoopbackSocketServer StartUnixSocket(
        string? unixSocketPath,
        string tempFilePrefix,
        Func<Socket, CancellationToken, Task> clientHandler,
        int backlog = 64)
    {
        string path = string.IsNullOrWhiteSpace(unixSocketPath)
            ? Path.Combine(Path.GetTempPath(), $"{tempFilePrefix}-{Guid.NewGuid():N}.sock")
            : Path.GetFullPath(unixSocketPath);

        string? parentDir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        SecureFileOperations.TryDeleteFile(path);

        Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(backlog);
            Uri uri = new("http://localhost/");
            return new LoopbackSocketServer(
                listener,
                uri,
                path,
                port: 0,
                ownsUnixSocketFile: true,
                clientHandler,
                backlog);
        }
        catch
        {
            listener.Dispose();
            SecureFileOperations.TryDeleteFile(path);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();

        try
        {
#pragma warning disable VSTHRD003
            await _acceptLoopTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        bool allClientsDrained = await DrainActiveClientsAsync().ConfigureAwait(false);

        if (_ownsUnixSocketFile && !string.IsNullOrEmpty(UnixSocketPath))
        {
            SecureFileOperations.TryDeleteFile(UnixSocketPath);
        }

        if (allClientsDrained)
        {
            _connectionSlots.Dispose();
        }

        _shutdownCts.Dispose();
    }

    private async Task<bool> DrainActiveClientsAsync()
    {
        Task[] snapshot = [.. _activeClients.Keys];
        if (snapshot.Length == 0)
        {
            return true;
        }

        try
        {
#pragma warning disable VSTHRD003
            await Task.WhenAll(snapshot).WaitAsync(s_clientDrainGrace).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            return true;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }

#pragma warning disable VSTHRD103 // Timeout of 0ms is a non-blocking try-acquire.
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_connectionSlots.Wait(0, CancellationToken.None))
#pragma warning restore VSTHRD103
            {
                client.Dispose();
                continue;
            }

            Task clientTask;
            try
            {
                clientTask = BackgroundTaskRunner.RunDetached(() => HandleClientWithSlotAsync(client, ct));
            }
            catch
            {
                _connectionSlots.Release();
                client.Dispose();
                throw;
            }

            if (!clientTask.IsCompleted)
            {
                _activeClients.TryAdd(clientTask, 0);
                _ = clientTask.ContinueWith(
                    static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
                    _activeClients,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private async Task HandleClientWithSlotAsync(Socket client, CancellationToken ct)
    {
        try
        {
            await _clientHandler(client, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            // Client handler exited during disconnect or shutdown.
        }
        finally
        {
            client.Dispose();
            _connectionSlots.Release();
        }
    }
}
