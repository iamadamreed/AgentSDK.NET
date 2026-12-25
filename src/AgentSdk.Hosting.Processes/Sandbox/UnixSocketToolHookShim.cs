using System.Buffers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;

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
    private static readonly byte[] s_newline = [(byte)'\n'];

    private readonly Socket _listener;
    private readonly bool _ownsSocketFile;
    private readonly KeyValuePair<string, byte[]?>[] _protectedBaselines;
    private readonly IRuntimePermissionCallback? _permissionCallback;
    private readonly Func<ToolHookEvent, CancellationToken, ValueTask<ToolHookVerdict>>? _checkCallback;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _acceptLoopTask;
    private int _disposed;

    private UnixSocketToolHookShim(
        Socket listener,
        string socketPath,
        bool ownsSocketFile,
        KeyValuePair<string, byte[]?>[] protectedBaselines,
        IRuntimePermissionCallback? permissionCallback,
        Func<ToolHookEvent, CancellationToken, ValueTask<ToolHookVerdict>>? checkCallback,
        TimeSpan checkTimeout)
    {
        _listener = listener;
        SocketPath = socketPath;
        _ownsSocketFile = ownsSocketFile;
        _protectedBaselines = protectedBaselines;
        _permissionCallback = permissionCallback;
        _checkCallback = checkCallback;
        CheckTimeout = checkTimeout;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
    }

    /// <summary>Gets the bound Unix domain socket path.</summary>
    public string SocketPath { get; }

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

        string? parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        TryDeleteFile(resolvedPath);

        Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(resolvedPath));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(resolvedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(64);
            return Task.FromResult(new UnixSocketToolHookShim(
                listener,
                resolvedPath,
                ownsSocketFile: true,
                baselines,
                permissionCallback,
                checkCallback,
                effectiveTimeout));
        }
        catch
        {
            listener.Dispose();
            TryDeleteFile(resolvedPath);
            throw;
        }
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
        using NetworkStream stream = new(client, ownsSocket: false);

        await WriteFrameAsync(stream, SerializeEvent(hookEvent), ct).ConfigureAwait(false);
        byte[]? responseBytes = await ReadLineAsync(stream, ct).ConfigureAwait(false);
        if (responseBytes is null)
        {
            return ToolHookVerdict.Deny("Hook shim closed the connection without returning a verdict.");
        }

        return DeserializeVerdict(responseBytes);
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

        if (_ownsSocketFile)
        {
            TryDeleteFile(SocketPath);
        }

        _shutdownCts.Dispose();
    }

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
            using JsonDocument doc = JsonDocument.Parse(utf8Json.ToArray());
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!root.TryGetProperty("eventType"u8, out JsonElement eventTypeEl)
                || eventTypeEl.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string eventType = eventTypeEl.GetString() ?? string.Empty;
            string? toolName = ReadOptionalString(root, "toolName"u8);
            string? toolCallId = ReadOptionalString(root, "toolCallId"u8);
            string? inputJson = ReadOptionalString(root, "inputJson"u8);
            string? outputJson = ReadOptionalString(root, "outputJson"u8);
            return new ToolHookEvent(eventType, toolName, toolCallId, inputJson, outputJson);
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
            using JsonDocument doc = JsonDocument.Parse(utf8Json.ToArray());
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("allowed"u8, out JsonElement allowedEl)
                || (allowedEl.ValueKind != JsonValueKind.True && allowedEl.ValueKind != JsonValueKind.False))
            {
                return ToolHookVerdict.Deny("Malformed hook verdict payload.");
            }

            bool allowed = allowedEl.GetBoolean();
            string? reason = ReadOptionalString(root, "reason"u8);
            IReadOnlyList<string>? tampered = ReadOptionalStringArray(root, "tamperedFiles"u8);
            return new ToolHookVerdict(allowed, reason, tampered);
        }
        catch (JsonException)
        {
            return ToolHookVerdict.Deny("Malformed hook verdict JSON.");
        }
    }

    internal static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.WriteAsync(s_newline, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        ArrayBufferWriter<byte> line = new(256);
        byte[] oneByte = new byte[1];
        while (line.WrittenCount < MaxFrameBytes)
        {
            int read = await stream.ReadAsync(oneByte, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return line.WrittenCount == 0 ? null : line.WrittenMemory.ToArray();
            }

            if (oneByte[0] == (byte)'\n')
            {
                return line.WrittenMemory.ToArray();
            }

            if (oneByte[0] != (byte)'\r')
            {
                line.Write(oneByte);
            }
        }

        return null;
    }

    private static string? ReadOptionalString(JsonElement root, ReadOnlySpan<byte> propertyName)
    {
        if (root.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        return null;
    }

    private static List<string>? ReadOptionalStringArray(JsonElement root, ReadOnlySpan<byte> propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> values = [];
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is string text)
            {
                values.Add(text);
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

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using NetworkStream stream = new(client, ownsSocket: false);
                while (!ct.IsCancellationRequested)
                {
                    byte[]? line = await ReadLineAsync(stream, ct).ConfigureAwait(false);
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
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
