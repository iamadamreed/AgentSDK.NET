using System.Buffers;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Cross-platform client IPC transport helpers (Unix domain sockets and Windows current-user named pipes)
/// with single-write newline-delimited source-generated JSON framing.
/// </summary>
internal static class HolderIpcTransport
{
    private static readonly NullBufferWriter s_nullBufferWriter = new();

    [ThreadStatic]
    private static Utf8JsonWriter? t_jsonWriter;

    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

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
        using PooledBufferWriter buffer = new(256);
        SerializeWithReusableWriter(buffer, value, typeInfo);

        Span<byte> nl = buffer.GetSpan(1);
        nl[0] = (byte)'\n';
        buffer.Advance(1);

        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static void SerializeWithReusableWriter<T>(
        PooledBufferWriter buffer,
        T value,
        JsonTypeInfo<T> typeInfo)
    {
        Utf8JsonWriter writer = t_jsonWriter ??= new Utf8JsonWriter(buffer);
        try
        {
            writer.Reset(buffer);
            JsonSerializer.Serialize(writer, value, typeInfo);
            writer.Flush();
        }
        finally
        {
            writer.Reset(s_nullBufferWriter);
        }
    }

    internal static async Task<T?> ReadJsonLineAsync<T>(
        PipeReader reader,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        while (true)
        {
            ReadResult result = await reader.ReadAsync(ct).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            if (TryReadAndDeserializeLine(in buffer, result.IsCompleted, typeInfo, out SequencePosition consumed, out T? value))
            {
                reader.AdvanceTo(consumed);
                return value;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    private static bool TryReadAndDeserializeLine<T>(
        in ReadOnlySequence<byte> buffer,
        bool isCompleted,
        JsonTypeInfo<T> typeInfo,
        out SequencePosition consumed,
        out T? value)
    {
        consumed = buffer.End;
        value = default;

        SequenceReader<byte> seqReader = new(buffer);
        if (seqReader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n', advancePastDelimiter: true))
        {
            line = TrimTrailingCarriageReturn(line);
            consumed = seqReader.Position;
            value = DeserializeSequence(in line, typeInfo);
            return true;
        }

        if (isCompleted)
        {
            if (buffer.IsEmpty)
            {
                return true;
            }

            ReadOnlySequence<byte> tail = TrimTrailingCarriageReturn(buffer);
            value = DeserializeSequence(in tail, typeInfo);
            return true;
        }

        return false;
    }

    private static T? DeserializeSequence<T>(in ReadOnlySequence<byte> line, JsonTypeInfo<T> typeInfo)
    {
        if (line.IsEmpty)
        {
            return default;
        }

        if (line.IsSingleSegment)
        {
            return JsonSerializer.Deserialize(line.FirstSpan, typeInfo);
        }

        Utf8JsonReader jsonReader = new(line);
        return JsonSerializer.Deserialize(ref jsonReader, typeInfo);
    }

    private static ReadOnlySequence<byte> TrimTrailingCarriageReturn(ReadOnlySequence<byte> line)
    {
        if (line.Length == 0)
        {
            return line;
        }

        if (line.IsSingleSegment)
        {
            ReadOnlySpan<byte> span = line.FirstSpan;
            return span[^1] == (byte)'\r' ? line.Slice(0, span.Length - 1) : line;
        }

        return line.Slice(line.Length - 1, 1).FirstSpan[0] == (byte)'\r'
            ? line.Slice(0, line.Length - 1)
            : line;
    }

    private static async Task<Stream> ConnectNamedPipeAsync(string pipeName, CancellationToken ct)
    {
        NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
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

    private sealed class NullBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => Memory<byte>.Empty;

        public Span<byte> GetSpan(int sizeHint = 0) => Span<byte>.Empty;
    }
}
