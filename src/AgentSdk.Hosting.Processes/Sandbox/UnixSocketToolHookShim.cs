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
            await WriteFrameAsync(stream, SerializeEvent(hookEvent), ct).ConfigureAwait(false);
            byte[]? responseBytes = await ReadLineAsync(stream, ct).ConfigureAwait(false);
            if (responseBytes is null)
            {
                return ToolHookVerdict.Deny("Hook shim closed the connection without returning a verdict.");
            }

            return DeserializeVerdict(responseBytes);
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

        List<string> tampered = DetectTamperedFiles();
        if (tampered.Count > 0)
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
        ArrayBufferWriter<byte> buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer))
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
            writer.Flush();
        }

        return buffer.WrittenMemory.ToArray();
    }

    internal static ToolHookEvent? DeserializeEvent(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json);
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
        catch (JsonException)
        {
            return null;
        }
    }

    internal static byte[] SerializeVerdict(ToolHookVerdict verdict)
    {
        ArrayBufferWriter<byte> buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer))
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
            writer.Flush();
        }

        return buffer.WrittenMemory.ToArray();
    }

    internal static ToolHookVerdict DeserializeVerdict(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            Utf8JsonReader reader = new(utf8Json);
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

            return allowed is bool isAllowed
                ? new ToolHookVerdict(isAllowed, reason, tampered)
                : ToolHookVerdict.Deny("Malformed hook verdict payload.");
        }
        catch (JsonException)
        {
            return ToolHookVerdict.Deny("Malformed hook verdict JSON.");
        }
    }

    internal static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        ArrayBufferWriter<byte> writer = new(payload.Length + 1);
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

    private static async Task<byte[]?> ReadLineFromPipeAsync(PipeReader reader, CancellationToken ct)
    {
        while (true)
        {
            ReadResult result = await reader.ReadAsync(ct).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            SequenceReader<byte> seqReader = new(buffer);
            if (seqReader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n', advancePastDelimiter: true))
            {
                if (line.Length > 0 && line.Slice(line.Length - 1, 1).FirstSpan[0] == (byte)'\r')
                {
                    line = line.Slice(0, line.Length - 1);
                }

                if (line.Length > MaxFrameBytes)
                {
                    reader.AdvanceTo(buffer.End);
                    return null;
                }

                byte[] payload = line.IsEmpty ? [] : line.ToArray();
                reader.AdvanceTo(seqReader.Position);
                return payload;
            }

            if (buffer.Length > MaxFrameBytes + 1)
            {
                reader.AdvanceTo(buffer.End);
                return null;
            }

            if (result.IsCompleted)
            {
                if (buffer.IsEmpty)
                {
                    reader.AdvanceTo(buffer.End);
                    return null;
                }

                ReadOnlySequence<byte> tail = buffer;
                if (tail.Length > 0 && tail.Slice(tail.Length - 1, 1).FirstSpan[0] == (byte)'\r')
                {
                    tail = tail.Slice(0, tail.Length - 1);
                }

                byte[] payload = tail.Length > MaxFrameBytes ? [] : tail.ToArray();
                reader.AdvanceTo(buffer.End);
                return tail.Length > MaxFrameBytes ? null : payload;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
        }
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

    private static byte[]? TryHashFile(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return null;
        }

        using FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(fs);
    }

    private List<string> DetectTamperedFiles()
    {
        List<string> tampered = [];
        foreach (KeyValuePair<string, byte[]?> baseline in _protectedBaselines)
        {
            byte[]? current;
            try
            {
                current = TryHashFile(baseline.Key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                tampered.Add(baseline.Key);
                continue;
            }

            bool unchanged = (baseline.Value is null && current is null)
                || (baseline.Value is not null && current is not null && CryptographicOperations.FixedTimeEquals(baseline.Value, current));
            if (!unchanged)
            {
                tampered.Add(baseline.Key);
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
                            byte[]? line = await ReadLineFromPipeAsync(reader, ct).ConfigureAwait(false);
                            if (line is null)
                            {
                                break;
                            }

                            ToolHookEvent? hookEvent = DeserializeEvent(line);
                            ToolHookVerdict verdict = hookEvent is null
                                ? ToolHookVerdict.Deny("Malformed hook event JSON.")
                                : await EvaluateAsync(hookEvent, ct).ConfigureAwait(false);

                            await WriteFrameAsync(stream, SerializeVerdict(verdict), ct).ConfigureAwait(false);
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
}
