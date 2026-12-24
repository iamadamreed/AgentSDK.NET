using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Cross-platform client IPC transport helpers (Unix domain sockets and Windows current-user named pipes)
/// with newline-delimited source-generated JSON framing.
/// </summary>
internal static class HolderIpcTransport
{
    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] s_newline = [(byte)'\n'];

    internal static async Task<Stream?> TryConnectClientAsync(
        string endpointPath,
        TimeSpan timeout,
        bool requirePeerCredentialCheck,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero)
        {
            timeoutCts.CancelAfter(timeout);
        }

        try
        {
            return OperatingSystem.IsWindows()
                ? await ConnectNamedPipeAsync(endpointPath, timeoutCts.Token).ConfigureAwait(false)
                : await ConnectUnixSocketAsync(endpointPath, requirePeerCredentialCheck, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static async Task WriteJsonLineAsync<T>(
        Stream stream,
        T value,
        JsonTypeInfo<T> typeInfo,
        SemaphoreSlim writeLock,
        CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(json, ct).ConfigureAwait(false);
            await stream.WriteAsync(s_newline, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    internal static async Task<T?> ReadJsonLineAsync<T>(
        StreamReader reader,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (line is null)
        {
            return default;
        }

        return JsonSerializer.Deserialize(line, typeInfo);
    }

    private static async Task<Stream> ConnectNamedPipeAsync(string pipeName, CancellationToken ct)
    {
        NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(ct).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<Stream> ConnectUnixSocketAsync(
        string socketPath,
        bool requirePeerCredentialCheck,
        CancellationToken ct)
    {
        Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
            if (requirePeerCredentialCheck && !HolderIpcPeerAuth.IsAuthorizedPeer(socket))
            {
                throw new UnauthorizedAccessException("Holder IPC endpoint peer credential check failed.");
            }

            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
