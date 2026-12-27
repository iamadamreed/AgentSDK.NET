using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Lightweight <c>AF_UNIX</c> newline-delimited JSON tool-hook shim evaluating protected-file SHA-256
/// tamper checks, an optional <see cref="IRuntimePermissionCallback"/>, and a bounded check callback
/// (<c>&lt;= 3s</c>) for <see cref="ToolHookEvent.PreToolUse"/>, <see cref="ToolHookEvent.PostToolUse"/>,
/// and <see cref="ToolHookEvent.PostToolBatch"/> events.
/// </summary>
public sealed class UnixSocketToolHookShim : IAsyncDisposable
{
    private const int MaxFrameBytes = 1024 * 1024;
    private static readonly TimeSpan s_maxCheckTimeout = TimeSpan.FromSeconds(3);
    private static readonly NullBufferWriter s_nullBufferWriter = new();

    [ThreadStatic]
    private static Utf8JsonWriter? t_jsonWriter;

    private readonly LoopbackSocketServer _server;
    private readonly KeyValuePair<string, byte[]?>[] _protectedBaselines;
    private readonly IRuntimePermissionCallback? _permissionCallback;
    private readonly Func<ToolHookEvent, CancellationToken, ValueTask<ToolHookVerdict>>? _checkCallback;

    private UnixSocketToolHookShim(
        string socketPath,
        KeyValuePair<string, byte[]?>[] protectedBaselines,
        IRuntimePermissionCallback? permissionCallback,
        Func<ToolHookEvent, CancellationToken, ValueTask<ToolHookVerdict>>? checkCallback,
        TimeSpan checkTimeout)
    {
        _protectedBaselines = protectedBaselines;
        _permissionCallback = permissionCallback;
        _checkCallback = checkCallback;
        CheckTimeout = checkTimeout;
        _server = LoopbackSocketServer.StartUnixSocket(socketPath, "agentsdk-hook", HandleClientAsync);
    }

    /// <summary>Gets the bound Unix domain socket path.</summary>
    public string SocketPath => _server.UnixSocketPath!;

    /// <summary>Gets the bounded timeout enforced for permission and check callbacks.</summary>
    public TimeSpan CheckTimeout { get; }

    /// <summary>
    /// Starts a new <see cref="UnixSocketToolHookShim"/> listening on an <c>AF_UNIX</c> stream socket.
    /// </summary>
    /// <param name="socketPath">Optional explicit Unix socket path; generates a temporary socket path when omitted.</param>
    /// <param name="protectedFiles">Optional file paths snapshotted by SHA-256 at startup for tamper detection.</param>
    /// <param name="permissionCallback">Optional runtime permission callback evaluated for <see cref="ToolHookEvent.PreToolUse"/> events.</param>
    /// <param name="checkCallback">Optional bounded hook check callback returning a <see cref="ToolHookVerdict"/>.</param>
    /// <param name="checkTimeout">Optional timeout applied to callbacks; must be positive and <c>&lt;= 3s</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The running hook shim instance.</returns>
    public static Task<UnixSocketToolHookShim> StartAsync(
        string? socketPath = null,
        IReadOnlyList<string>? protectedFiles = null,
        IRuntimePermissionCallback? permissionCallback = null,
        Func<ToolHookEvent, CancellationToken, ValueTask<ToolHookVerdict>>? checkCallback = null,
        TimeSpan? checkTimeout = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        TimeSpan effectiveTimeout = checkTimeout ?? s_maxCheckTimeout;
        if (effectiveTimeout <= TimeSpan.Zero || effectiveTimeout > s_maxCheckTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(checkTimeout),
                checkTimeout,
                "Check timeout must be greater than zero and at most 3 seconds.");
        }

        KeyValuePair<string, byte[]?>[] baselines = SnapshotProtectedFiles(protectedFiles);
        string resolvedPath = string.IsNullOrWhiteSpace(socketPath)
            ? Path.Combine(Path.GetTempPath(), $"agentsdk-hook-{Guid.NewGuid():N}.sock")
            : Path.GetFullPath(socketPath);

        return Task.FromResult(new UnixSocketToolHookShim(
            resolvedPath,
            baselines,
            permissionCallback,
            checkCallback,
            effectiveTimeout));
    }

    /// <summary>
    /// Connects to an active shim socket, sends a single <see cref="ToolHookEvent"/>, and reads its <see cref="ToolHookVerdict"/>.
    /// </summary>
    /// <param name="socketPath">Path to the listening Unix domain socket.</param>
    /// <param name="hookEvent">Hook event payload to send.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The decoded <see cref="ToolHookVerdict"/>.</returns>
    public static async Task<ToolHookVerdict> SendAsync(
        string socketPath,
        ToolHookEvent hookEvent,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        ArgumentNullException.ThrowIfNull(hookEvent);

        using Socket client = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
        NetworkStream stream = new(client, ownsSocket: false);
        await using (stream.ConfigureAwait(false))
        {
            await WriteJsonLineAsync(stream, hookEvent, static (writer, ev) => WriteEventJson(writer, ev), ct)
                .ConfigureAwait(false);
            PipeReader reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            try
            {
                (bool hasLine, ToolHookVerdict verdict) = await ReadAndParseLineAsync(
                    reader,
                    static (in line) => DeserializeVerdict(in line),
                    ct).ConfigureAwait(false);
                if (!hasLine)
                {
                    return ToolHookVerdict.Deny("Hook shim closed the connection without returning a verdict.");
                }

                return verdict;
            }
            finally
            {
                await reader.CompleteAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Evaluates a <see cref="ToolHookEvent"/> directly against tamper checks, permission callback, and check callback.
    /// </summary>
    /// <param name="hookEvent">Hook event to evaluate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resulting <see cref="ToolHookVerdict"/>.</returns>
    public async ValueTask<ToolHookVerdict> EvaluateAsync(ToolHookEvent hookEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hookEvent);

        if (!IsSupportedEventType(hookEvent.EventType))
        {
            return ToolHookVerdict.Deny("Unsupported hook event type.");
        }

        List<string>? tampered = DetectTamperedFiles();
        if (tampered is not null)
        {
            return ToolHookVerdict.Deny("Protected file integrity check failed.", tampered);
        }

        if (_permissionCallback is not null
            && string.Equals(hookEvent.EventType, ToolHookEvent.PreToolUse, StringComparison.Ordinal))
        {
            ToolHookVerdict? permissionVerdict = await EvaluatePermissionAsync(hookEvent, ct).ConfigureAwait(false);
            if (permissionVerdict is not null)
            {
                return permissionVerdict;
            }
        }

        if (_checkCallback is not null)
        {
            return await EvaluateCheckCallbackAsync(hookEvent, ct).ConfigureAwait(false);
        }

        return ToolHookVerdict.Allow;
    }

    /// <summary>Stops accepting connections, closes the listener socket, and deletes the socket file.</summary>
    public ValueTask DisposeAsync() => _server.DisposeAsync();

    internal static byte[] SerializeEvent(ToolHookEvent hookEvent)
    {
        using PooledBufferWriter buffer = new(128);
        WriteJsonWithReusableWriter(buffer, hookEvent, static (writer, ev) => WriteEventJson(writer, ev));
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteEventJson(Utf8JsonWriter writer, ToolHookEvent hookEvent)
    {
        writer.WriteStartObject();
        writer.WriteString("eventType"u8, hookEvent.EventType);
        if (hookEvent.ToolName is not null)
        {
            writer.WriteString("toolName"u8, hookEvent.ToolName);
        }

        if (hookEvent.ToolCallId is not null)
        {
            writer.WriteString("toolCallId"u8, hookEvent.ToolCallId);
        }

        if (hookEvent.InputJson is not null)
        {
            writer.WriteString("inputJson"u8, hookEvent.InputJson);
        }

        if (hookEvent.OutputJson is not null)
        {
            writer.WriteString("outputJson"u8, hookEvent.OutputJson);
        }

        writer.WriteEndObject();
    }

    internal static ToolHookEvent? DeserializeEvent(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json);
            return DeserializeEventCore(ref reader);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ToolHookEvent? DeserializeEvent(in ReadOnlySequence<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json);
            return DeserializeEventCore(ref reader);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ToolHookEvent? DeserializeEventCore(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        string? eventType = null;
        string? toolName = null;
        string? toolCallId = null;
        string? inputJson = null;
        string? outputJson = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return null;
            }

            if (reader.ValueTextEquals("eventType"u8))
            {
                eventType = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("toolName"u8))
            {
                toolName = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("toolCallId"u8))
            {
                toolCallId = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("inputJson"u8))
            {
                inputJson = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("outputJson"u8))
            {
                outputJson = ReadNullableString(ref reader);
            }
            else
            {
                if (!reader.Read())
                {
                    return null;
                }

                reader.Skip();
            }
        }

        return eventType is null ? null : new ToolHookEvent(eventType, toolName, toolCallId, inputJson, outputJson);
    }

    internal static byte[] SerializeVerdict(ToolHookVerdict verdict)
    {
        using PooledBufferWriter buffer = new(128);
        WriteJsonWithReusableWriter(buffer, verdict, static (writer, v) => WriteVerdictJson(writer, v));
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteVerdictJson(Utf8JsonWriter writer, ToolHookVerdict verdict)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("allowed"u8, verdict.Allowed);
        if (verdict.Reason is not null)
        {
            writer.WriteString("reason"u8, verdict.Reason);
        }

        if (verdict.TamperedFiles is not null && verdict.TamperedFiles.Count > 0)
        {
            writer.WritePropertyName("tamperedFiles"u8);
            writer.WriteStartArray();
            foreach (string file in verdict.TamperedFiles)
            {
                writer.WriteStringValue(file);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    internal static ToolHookVerdict DeserializeVerdict(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json);
            return DeserializeVerdictCore(ref reader);
        }
        catch (JsonException)
        {
            return ToolHookVerdict.Deny("Malformed hook verdict JSON.");
        }
    }

    internal static ToolHookVerdict DeserializeVerdict(in ReadOnlySequence<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json);
            return DeserializeVerdictCore(ref reader);
        }
        catch (JsonException)
        {
            return ToolHookVerdict.Deny("Malformed hook verdict JSON.");
        }
    }

    private static ToolHookVerdict DeserializeVerdictCore(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return ToolHookVerdict.Deny("Malformed hook verdict payload.");
        }

        bool? allowed = null;
        string? reason = null;
        List<string>? tampered = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return ToolHookVerdict.Deny("Malformed hook verdict payload.");
            }

            if (reader.ValueTextEquals("allowed"u8))
            {
                if (!reader.Read() || reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    return ToolHookVerdict.Deny("Malformed hook verdict payload.");
                }

                allowed = reader.GetBoolean();
            }
            else if (reader.ValueTextEquals("reason"u8))
            {
                reason = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("tamperedFiles"u8))
            {
                tampered = ReadOptionalStringArray(ref reader);
            }
            else
            {
                if (!reader.Read())
                {
                    return ToolHookVerdict.Deny("Malformed hook verdict payload.");
                }

                reader.Skip();
            }
        }

        return allowed is { } isAllowed
            ? new ToolHookVerdict(isAllowed, reason, tampered)
            : ToolHookVerdict.Deny("Malformed hook verdict payload.");
    }

    private static async Task WriteJsonLineAsync<TState>(
        Stream stream,
        TState state,
        Action<Utf8JsonWriter, TState> writeAction,
        CancellationToken ct)
    {
        using PooledBufferWriter buffer = new(128);
        WriteJsonWithReusableWriter(buffer, state, writeAction);
        Span<byte> nl = buffer.GetSpan(1);
        nl[0] = (byte)'\n';
        buffer.Advance(1);

        await stream.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void WriteJsonWithReusableWriter<TState>(
        PooledBufferWriter buffer,
        TState state,
        Action<Utf8JsonWriter, TState> writeAction)
    {
        Utf8JsonWriter writer = t_jsonWriter ??= new Utf8JsonWriter(buffer);
        try
        {
            writer.Reset(buffer);
            writeAction(writer, state);
            writer.Flush();
        }
        finally
        {
            writer.Reset(s_nullBufferWriter);
        }
    }

    internal static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        using PooledBufferWriter writer = new(payload.Length + 1);
        writer.Write(payload);
        Span<byte> nl = writer.GetSpan(1);
        nl[0] = (byte)'\n';
        writer.Advance(1);

        await stream.WriteAsync(writer.WrittenMemory, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        PipeReader reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            return await ReadLineFromPipeAsync(reader, ct).ConfigureAwait(false);
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private delegate T SequenceParser<out T>(in ReadOnlySequence<byte> line);

    private static async Task<(bool HasLine, T Value)> ReadAndParseLineAsync<T>(
        PipeReader reader,
        SequenceParser<T> parser,
        CancellationToken ct)
    {
        while (true)
        {
            ReadResult result = await reader.ReadAsync(ct).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            if (TryParseLineFromBuffer(in buffer, result.IsCompleted, parser, out SequencePosition consumed, out bool hasLine, out bool exceeded, out T? value))
            {
                reader.AdvanceTo(consumed);
                return exceeded ? (false, default!) : (hasLine, value!);
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    private static bool TryParseLineFromBuffer<T>(
        in ReadOnlySequence<byte> buffer,
        bool isCompleted,
        SequenceParser<T> parser,
        out SequencePosition consumed,
        out bool hasLine,
        out bool exceeded,
        out T? value)
    {
        consumed = buffer.End;
        hasLine = false;
        exceeded = false;
        value = default;

        SequenceReader<byte> seqReader = new(buffer);
        if (seqReader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n', advancePastDelimiter: true))
        {
            line = TrimTrailingCarriageReturn(line);
            if (line.Length > MaxFrameBytes)
            {
                exceeded = true;
                return true;
            }

            value = parser(in line);
            consumed = seqReader.Position;
            hasLine = true;
            return true;
        }

        if (buffer.Length > MaxFrameBytes + 1)
        {
            exceeded = true;
            return true;
        }

        if (isCompleted)
        {
            if (buffer.IsEmpty)
            {
                return true;
            }

            ReadOnlySequence<byte> tail = TrimTrailingCarriageReturn(buffer);
            if (tail.Length > MaxFrameBytes)
            {
                exceeded = true;
                return true;
            }

            value = parser(in tail);
            hasLine = true;
            return true;
        }

        return false;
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

    private static async Task<byte[]?> ReadLineFromPipeAsync(PipeReader reader, CancellationToken ct)
    {
        (bool hasLine, byte[]? payload) = await ReadAndParseLineAsync(
            reader,
            static (in line) => line.IsEmpty ? [] : line.ToArray(),
            ct).ConfigureAwait(false);
        return hasLine ? payload : null;
    }

    private static string? ReadNullableString(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        if (reader.TokenType != JsonTokenType.Null)
        {
            reader.Skip();
        }

        return null;
    }

    private static List<string>? ReadOptionalStringArray(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        List<string> values = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text)
            {
                values.Add(text);
            }
            else
            {
                reader.Skip();
            }
        }

        return values.Count == 0 ? null : values;
    }

    private static bool IsSupportedEventType(string eventType) =>
        string.Equals(eventType, ToolHookEvent.PreToolUse, StringComparison.Ordinal)
        || string.Equals(eventType, ToolHookEvent.PostToolUse, StringComparison.Ordinal)
        || string.Equals(eventType, ToolHookEvent.PostToolBatch, StringComparison.Ordinal);

    private static KeyValuePair<string, byte[]?>[] SnapshotProtectedFiles(IReadOnlyList<string>? protectedFiles)
    {
        if (protectedFiles is null || protectedFiles.Count == 0)
        {
            return [];
        }

        KeyValuePair<string, byte[]?>[] snapshots = new KeyValuePair<string, byte[]?>[protectedFiles.Count];
        for (int i = 0; i < protectedFiles.Count; i++)
        {
            string fullPath = Path.GetFullPath(protectedFiles[i]);
            byte[]? digest = TryHashFile(fullPath);
            snapshots[i] = new KeyValuePair<string, byte[]?>(fullPath, digest);
        }

        return snapshots;
    }

    private static bool TryHashFile(string fullPath, Span<byte> destination)
    {
        if (!File.Exists(fullPath))
        {
            return false;
        }

        using FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        SHA256.HashData(fs, destination);
        return true;
    }

    private static byte[]? TryHashFile(string fullPath)
    {
        byte[] digest = new byte[SHA256.HashSizeInBytes];
        return TryHashFile(fullPath, digest) ? digest : null;
    }

    private List<string>? DetectTamperedFiles()
    {
        List<string>? tampered = null;
        Span<byte> hashBuffer = stackalloc byte[SHA256.HashSizeInBytes];

        foreach (KeyValuePair<string, byte[]?> baseline in _protectedBaselines)
        {
            bool exists;
            try
            {
                exists = TryHashFile(baseline.Key, hashBuffer);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (tampered ??= []).Add(baseline.Key);
                continue;
            }

            bool unchanged = (baseline.Value is null && !exists)
                || (baseline.Value is not null && exists && CryptographicOperations.FixedTimeEquals(baseline.Value, hashBuffer));
            if (!unchanged)
            {
                (tampered ??= []).Add(baseline.Key);
            }
        }

        return tampered;
    }

    private async ValueTask<ToolHookVerdict?> EvaluatePermissionAsync(ToolHookEvent hookEvent, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CheckTimeout);

        try
        {
            ToolPermissionRequest request = new(
                hookEvent.ToolCallId ?? string.Empty,
                hookEvent.ToolName ?? string.Empty,
                CanonicalToolKind.Unknown,
                hookEvent.InputJson ?? "{}");
            ToolPermissionDecision decision = await _permissionCallback!.EvaluateAsync(request, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!decision.Allowed)
            {
                string reason = string.IsNullOrWhiteSpace(decision.Reason)
                    ? "Denied by runtime permission callback."
                    : SecretRedactor.Redact(decision.Reason);
                return ToolHookVerdict.Deny(reason);
            }

            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolHookVerdict.Deny("Runtime permission callback timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolHookVerdict.Deny($"Runtime permission callback failed: {SecretRedactor.Redact(ex.Message)}");
        }
    }

    private async ValueTask<ToolHookVerdict> EvaluateCheckCallbackAsync(ToolHookEvent hookEvent, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CheckTimeout);

        try
        {
            return await _checkCallback!(hookEvent, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolHookVerdict.Deny("Hook check callback timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolHookVerdict.Deny($"Hook check callback failed: {SecretRedactor.Redact(ex.Message)}");
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = new(client, ownsSocket: false);
                await using (stream.ConfigureAwait(false))
                {
                    PipeReader reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            (bool hasLine, ToolHookEvent? hookEvent) = await ReadAndParseLineAsync(
                                reader,
                                static (in line) => DeserializeEvent(in line),
                                ct).ConfigureAwait(false);
                            if (!hasLine)
                            {
                                break;
                            }

                            ToolHookVerdict verdict = hookEvent is null
                                ? ToolHookVerdict.Deny("Malformed hook event JSON.")
                                : await EvaluateAsync(hookEvent, ct).ConfigureAwait(false);

                            await WriteJsonLineAsync(stream, verdict, static (writer, v) => WriteVerdictJson(writer, v), ct)
                                .ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        await reader.CompleteAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
            }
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
