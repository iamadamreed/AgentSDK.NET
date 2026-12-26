using System.IO.Pipes;
using System.Net.Sockets;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Cross-platform holder IPC server endpoint listener (owner-only Unix domain socket
/// on POSIX, current-user named pipe on Windows).
/// </summary>
internal sealed class HolderIpcListener : IDisposable
{
    private readonly string _endpointPath;
    private readonly bool _requirePeerCredentialCheck;
    private Socket? _unixListener;

    internal HolderIpcListener(string endpointPath, bool requirePeerCredentialCheck)
    {
        _endpointPath = endpointPath;
        _requirePeerCredentialCheck = requirePeerCredentialCheck;
    }

    internal void Bind()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SecureFileOperations.TryDeleteFile(_endpointPath);
        Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(_endpointPath));
            listener.Listen(backlog: 8);
            SecureFileOperations.ApplyOwnerOnlyFilePermissions(_endpointPath);
            _unixListener = listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    internal async Task<Stream?> AcceptClientAsync(CancellationToken ct)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? await AcceptNamedPipeClientAsync(ct).ConfigureAwait(false)
                : await AcceptUnixSocketClientAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        Socket? listener = Interlocked.Exchange(ref _unixListener, null);
        listener?.Dispose();
    }

    private async Task<Stream?> AcceptNamedPipeClientAsync(CancellationToken ct)
    {
        NamedPipeServerStream pipe = new(
            _endpointPath,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Stream?> AcceptUnixSocketClientAsync(CancellationToken ct)
    {
        Socket? listener = _unixListener;
        if (listener is null)
        {
            return null;
        }

        Socket clientSocket = await listener.AcceptAsync(ct).ConfigureAwait(false);
        if (_requirePeerCredentialCheck && !HolderIpcPeerAuth.IsAuthorizedPeer(clientSocket))
        {
            clientSocket.Dispose();
            return null;
        }

        return new NetworkStream(clientSocket, ownsSocket: true);
    }
}
