using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Acp;

/// <summary>
/// Stateful ACP v1 protocol connection implementing <see cref="IHarnessConnection"/>
/// over <see cref="JsonRpcConnection"/> with non-blocking handshake initialization.
/// </summary>
/// <remarks>
/// <para>
/// The handshake state machine advances purely as inbound frames arrive via <see cref="OnLineAsync"/>:
/// <c>Uninitialized</c> -&gt; <c>Initializing</c> (<c>initialize</c>) -&gt; <c>OpeningSession</c>
/// (<c>session/new</c>, <c>session/resume</c>, or <see cref="ForkRpcMethod"/>) -&gt; optional
/// <c>ConfiguringSession</c> (<c>session/set_config_option</c>) -&gt; <c>Ready</c>,
/// transitioning to <c>Failed</c> or <c>Closed</c> on handshake error, close, or process exit.
/// Prompts submitted before <c>Ready</c> are queued and flushed once the session opens and configures.
/// </para>
/// <para>
/// Providers customize wire differences through virtual hooks including <see cref="ForkRpcMethod"/>,
/// <see cref="WriteForkSessionParams"/>, <see cref="ExtractOpenedSessionId"/>, <see cref="ExtractToolCallName"/>,
/// <see cref="ClassifyPermissionToolCall"/>, <see cref="WriteSessionOpenMeta"/>,
/// <see cref="GetInitialSessionConfigOptions"/>, <see cref="NegotiateCapabilities"/>,
/// and <see cref="TryExtractProviderEvents"/>.
/// </para>
/// </remarks>
public abstract class AcpHarnessConnectionBase : IHarnessConnection, IDisposable
{
    private const int ProtocolVersion = 1;
    private const string ClientName = "AgentSDK.NET";
    private const string ClientVersion = "0.1.0";
    private const string YieldWaitMarker = "__YIELD_WAIT__";
    private const string DefaultJournalEpoch = "acp";
    private const int AuthOrQuotaErrorCode = -32000;
    private const int MethodNotFoundErrorCode = -32601;
    private const int MaxQueuedPrompts = 16;
    private const int DefaultMaxTurnOutputBytes = 8 * 1024 * 1024;

    private readonly HarnessStartSpec _spec;
    private readonly JsonRpcConnection _rpc;
    private readonly IRuntimePermissionCallback _permissionCallback;
    private readonly AgentCapabilities _staticCapabilities;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _connectionCts = new();
    private CancellationTokenSource? _handshakeTimeoutCts;
    private CancellationTokenSource? _handshakeLinkedCts;
    private readonly List<Task<JsonElement>> _pendingConfigTasks = [];
    private readonly Queue<QueuedPrompt> _pendingPrompts = new();
    private readonly Dictionary<string, string> _toolNamesByCallId = new(StringComparer.Ordinal);
    private readonly StringBuilder _assistantTextBuilder = new();
    private readonly StringBuilder _thinkingTextBuilder = new();

    private ConnectionPhase _phase = ConnectionPhase.Uninitialized;
    private AgentCapabilities _negotiatedCapabilities;
    private string _vendorSessionId;
    private string? _agentVersion;
    private bool _supportsSessionClose = true;
    private bool _hasOpenedSession;
    private ulong _lastLineNumber;

    private Task<JsonElement>? _initializeTask;
    private Task<JsonElement>? _sessionOpenTask;
    private Task<JsonElement>? _activePromptTask;

    private string? _activeTurnId;
    private string? _activePromptKey;
    private DateTimeOffset _turnStartedAtUtc;
    private ulong _assistantByteOffset;
    private bool _turnYielded;
    private bool _turnCancelled;
    private bool _assistantOutputTruncated;
    private bool _thinkingOutputTruncated;
    private long _turnCounter;
    private long _permissionCounter;
    private int _closed;
    private int _disposed;

    private List<AgentEvent>? _activeNotificationEvents;
    private ulong _activeSourceLine;
    private DateTimeOffset _activeReadAtUtc;

    /// <summary>
    /// Initializes a new instance of the <see cref="AcpHarnessConnectionBase"/> class.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="rpc">The JSON-RPC 2.0 connection bound to process stdin.</param>
    /// <param name="permissionCallback">The runtime permission evaluator.</param>
    /// <param name="staticCapabilities">Baseline static capabilities reported by the driver.</param>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    protected AcpHarnessConnectionBase(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback,
        AgentCapabilities staticCapabilities,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(rpc);
        ArgumentNullException.ThrowIfNull(permissionCallback);
        ArgumentNullException.ThrowIfNull(staticCapabilities);

        _spec = spec;
        _rpc = rpc;
        _permissionCallback = permissionCallback;
        _staticCapabilities = staticCapabilities;
        _negotiatedCapabilities = staticCapabilities;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _vendorSessionId = spec.VendorSessionId;
    }

    /// <inheritdoc />
    public AgentCapabilities NegotiatedCapabilities => _negotiatedCapabilities;

    /// <inheritdoc />
    public string VendorSessionId => _vendorSessionId;

    /// <inheritdoc />
    public bool IsQuiet => _activePromptTask is null && _pendingPrompts.Count == 0;

    /// <summary>Gets the session start specification.</summary>
    protected HarnessStartSpec Spec => _spec;

    /// <summary>Gets the agent version reported by the server during <c>initialize</c>.</summary>
    protected string? AgentVersion => _agentVersion;

    /// <summary>Gets the JSON-RPC method used when <see cref="StartMode.Fork"/> is requested.</summary>
    protected virtual string ForkRpcMethod => "session/fork";

    /// <summary>
    /// Gets a value indicating whether a forked session must be explicitly loaded via <c>session/load</c>
    /// before sending prompts or configuring session options.
    /// </summary>
    protected virtual bool RequiresPostForkSessionLoad => false;

    /// <summary>Gets the time provider associated with this connection.</summary>
    protected TimeProvider TimeProvider => _timeProvider;

    /// <summary>Gets the timeout applied to each ACP handshake RPC (<c>initialize</c>, session open, and initial config options).</summary>
    protected TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the maximum buffered assistant or thinking output size per turn in characters/bytes.</summary>
    protected int MaxTurnOutputBytes { get; init; } = DefaultMaxTurnOutputBytes;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct = default)
    {
        if (lineNumber <= _lastLineNumber)
        {
            return [];
        }

        _lastLineNumber = lineNumber;

        List<AgentEvent> events = [];
        int pendingBefore = _rpc.PendingRequestCount;
        _activeNotificationEvents = events;
        _activeSourceLine = lineNumber;
        _activeReadAtUtc = readAtUtc;
        try
        {
            await _rpc.ProcessInboundLineAsync(line, ct).ConfigureAwait(false);
        }
        finally
        {
            _activeNotificationEvents = null;
        }

        bool completedPendingRequest = _rpc.PendingRequestCount < pendingBefore;

        if (_phase == ConnectionPhase.Initializing && _initializeTask is { } initTask && (initTask.IsCompleted || completedPendingRequest))
        {
            await HandleInitializeCompletedAsync(initTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_phase == ConnectionPhase.OpeningSession && _sessionOpenTask is { } openTask && (openTask.IsCompleted || completedPendingRequest))
        {
            await HandleSessionOpenCompletedAsync(openTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_phase == ConnectionPhase.LoadingForkedSession && _sessionOpenTask is { } loadTask && (loadTask.IsCompleted || completedPendingRequest))
        {
            await HandlePostForkSessionLoadCompletedAsync(loadTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_phase == ConnectionPhase.ConfiguringSession && _pendingConfigTasks.Count > 0 && completedPendingRequest)
        {
            await HandleSessionConfigureProgressAsync(lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_activePromptTask is { } promptTask && (promptTask.IsCompleted || completedPendingRequest))
        {
            await HandlePromptCompletedAsync(promptTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }

        return events;
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo)
    {
        ArgumentNullException.ThrowIfNull(exitInfo);

        List<AgentEvent> events = [];
        DateTimeOffset now = _timeProvider.GetUtcNow();

        bool hadActiveTurn = _activePromptTask is not null && !string.IsNullOrEmpty(_activeTurnId);
        string? turnId = _activeTurnId;
        string? promptKey = _activePromptKey;
        DateTimeOffset turnStartedAtUtc = _turnStartedAtUtc;
        bool wasCancelled = _turnCancelled;

        _phase = ConnectionPhase.Closed;
        _activePromptTask = null;
        _pendingConfigTasks.Clear();
        _pendingPrompts.Clear();
        _toolNamesByCallId.Clear();
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _connectionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        DisposeHandshakeTimeout();
        _rpc.FailAllPending(new IOException($"ACP agent process exited ({exitInfo.Reason})."));

        if (hadActiveTurn && turnId is not null)
        {
            EmitProcessExitTurnEvent(events, now, turnId, promptKey, turnStartedAtUtc, wasCancelled, exitInfo.Reason);
            ClearTurnState();
        }

        events.Add(new AgentProcessEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = _lastLineNumber,
            SourceTimestampUtc = now,
            PublishedAtUtc = now,
            EventId = NextEventId(_lastLineNumber, events.Count),
            Phase = "exited",
            VendorSessionId = _vendorSessionId,
            AgentVersion = _agentVersion,
            ExitReason = exitInfo.Reason,
            ExitCode = exitInfo.ExitCode,
        });

        return events;
    }

    private void EmitProcessExitTurnEvent(
        List<AgentEvent> events,
        DateTimeOffset now,
        string turnId,
        string? promptKey,
        DateTimeOffset turnStartedAtUtc,
        bool wasCancelled,
        ProcessExitReason reason)
    {
        EmitFinalizedTurnItems(events, _lastLineNumber, now, turnId);
        events.Add(new TurnEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = _lastLineNumber,
            SourceTimestampUtc = now,
            PublishedAtUtc = now,
            EventId = NextEventId(_lastLineNumber, events.Count),
            TurnId = turnId,
            IsCompleted = true,
            PromptKey = promptKey,
            Outcome = wasCancelled ? TurnOutcome.Interrupted : TurnOutcome.ProcessExit,
            StopReason = reason.ToString(),
            DurationMs = ComputeDurationMs(turnStartedAtUtc, now),
        });
    }

    /// <inheritdoc />
    public ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sendKey);

        if (_phase is ConnectionPhase.Closed or ConnectionPhase.Failed)
        {
            throw new InvalidOperationException("Cannot send a prompt on a closed or failed ACP connection.");
        }

        if (_phase != ConnectionPhase.Ready || _activePromptTask is not null)
        {
            if (_pendingPrompts.Count >= MaxQueuedPrompts)
            {
                throw new InvalidOperationException($"Cannot queue more than {MaxQueuedPrompts} pending prompts on an ACP connection.");
            }

            _pendingPrompts.Enqueue(new QueuedPrompt(prompt, sendKey));
            return ValueTask.CompletedTask;
        }

        DispatchPrompt(prompt, sendKey, ct);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask CancelTurnAsync(CancellationToken ct = default)
    {
        if (_phase is ConnectionPhase.Closed or ConnectionPhase.Failed)
        {
            return;
        }

        _turnCancelled = true;
        if (string.IsNullOrWhiteSpace(_vendorSessionId))
        {
            return;
        }

        try
        {
            await _rpc.SendNotificationAsync(
                "session/cancel",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("sessionId"u8, _vendorSessionId);
                    writer.WriteEndObject();
                },
                ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc />
    public async ValueTask CloseAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        bool shouldSendClose = _hasOpenedSession && _supportsSessionClose && !string.IsNullOrWhiteSpace(_vendorSessionId);
        _phase = ConnectionPhase.Closed;
        _pendingConfigTasks.Clear();
        _pendingPrompts.Clear();

        if (shouldSendClose)
        {
            try
            {
                await _rpc.SendNotificationAsync(
                    "session/close",
                    writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteString("sessionId"u8, _vendorSessionId);
                        writer.WriteEndObject();
                    },
                    ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                await _connectionCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases resources owned by this connection.
    /// </summary>
    /// <param name="disposing">Whether managed resources should be disposed.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _phase = ConnectionPhase.Closed;
        _pendingConfigTasks.Clear();
        _pendingPrompts.Clear();
        _toolNamesByCallId.Clear();
        DisposeHandshakeTimeout();
        _rpc.Dispose();
        _connectionCts.Dispose();
    }

    /// <summary>
    /// Writes provider-specific metadata properties into the <c>session/new</c> params JSON object.
    /// </summary>
    /// <param name="writer">JSON writer positioned inside the session-open <c>params</c> object.</param>
    /// <param name="spec">The session start specification.</param>
    protected virtual void WriteSessionOpenMeta(Utf8JsonWriter writer, HarnessStartSpec spec)
    {
    }

    /// <summary>
    /// Returns optional <c>session/set_config_option</c> key/value pairs to apply after session open
    /// and before the connection transitions to <c>ready</c>.
    /// </summary>
    /// <param name="spec">The session start specification.</param>
    /// <returns>The ordered configuration options to apply; empty by default.</returns>
    protected virtual IReadOnlyList<KeyValuePair<string, string>> GetInitialSessionConfigOptions(HarnessStartSpec spec) => [];

    /// <summary>
    /// Writes the JSON-RPC <c>params</c> object for a <see cref="StartMode.Fork"/> request.
    /// </summary>
    /// <remarks>
    /// Defaults to standard ACP session-open params carrying <see cref="HarnessStartSpec.SourceVendorSessionId"/>.
    /// Providers with non-standard fork schemas override both <see cref="ForkRpcMethod"/> and this method.
    /// </remarks>
    /// <param name="writer">JSON writer positioned at the start of the <c>params</c> object.</param>
    /// <param name="spec">The session start specification.</param>
    protected virtual void WriteForkSessionParams(Utf8JsonWriter writer, HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(spec);
        WriteSessionOpenParams(writer, spec.SourceVendorSessionId, includeMeta: false);
    }

    /// <summary>
    /// Extracts the newly opened vendor session identifier from a session-open or fork RPC result.
    /// </summary>
    /// <remarks>
    /// Defaults to reading <c>sessionId</c>. Override when a provider returns a different field (for example <c>newSessionId</c>).
    /// </remarks>
    /// <param name="result">The JSON-RPC <c>result</c> payload.</param>
    /// <returns>The vendor session identifier, or <see langword="null"/> if absent.</returns>
    protected virtual string? ExtractOpenedSessionId(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object ? GetString(result, "sessionId"u8) : null;

    /// <summary>
    /// Extracts the canonical raw tool name from an ACP <c>tool_call</c> or permission <c>toolCall</c> object.
    /// </summary>
    /// <remarks>
    /// Defaults to checking <c>name</c>, <c>title</c>, <c>toolName</c>, and <c>kind</c> in order.
    /// Override for wrapper tools that nest the real tool name inside provider metadata or <c>rawInput</c>.
    /// </remarks>
    /// <param name="toolCall">The ACP tool call JSON object.</param>
    /// <returns>The extracted tool name, or <see langword="null"/> if none is present.</returns>
    protected virtual string? ExtractToolCallName(JsonElement toolCall) =>
        toolCall.ValueKind == JsonValueKind.Object
            ? GetString(toolCall, "name"u8)
                ?? GetString(toolCall, "title"u8)
                ?? GetString(toolCall, "toolName"u8)
                ?? GetString(toolCall, "kind"u8)
            : null;

    /// <summary>
    /// Classifies a permission request's <c>toolCall</c> payload into a <see cref="CanonicalToolKind"/>.
    /// </summary>
    /// <remarks>
    /// Defaults to delegating to <see cref="MapCanonicalToolKind"/> using <paramref name="rawToolName"/>.
    /// Override when wrapper metadata on <paramref name="toolCall"/> determines the true kind (for example MCP dispatchers).
    /// </remarks>
    /// <param name="toolCall">The ACP <c>toolCall</c> JSON object, or <c>default</c> when absent.</param>
    /// <param name="rawToolName">The extracted raw tool name.</param>
    /// <returns>The classified canonical tool kind.</returns>
    protected virtual CanonicalToolKind ClassifyPermissionToolCall(JsonElement toolCall, string rawToolName) =>
        MapCanonicalToolKind(rawToolName);

    /// <summary>
    /// Maps a vendor-specific raw tool name to a <see cref="CanonicalToolKind"/> for permission policy evaluation.
    /// </summary>
    /// <param name="rawToolName">The raw tool name or title supplied by the harness.</param>
    /// <returns>The classified canonical tool kind.</returns>
    protected virtual CanonicalToolKind MapCanonicalToolKind(string rawToolName)
    {
        if (string.IsNullOrWhiteSpace(rawToolName))
        {
            return CanonicalToolKind.Unknown;
        }

        if (rawToolName.StartsWith("mcp", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        if (rawToolName.Contains("read", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("view", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileRead;
        }

        if (rawToolName.Contains("search", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("grep", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("glob", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("find", StringComparison.OrdinalIgnoreCase))
        {
            return ClassifySearchToolKind(rawToolName);
        }

        if (rawToolName.Contains("write", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("edit", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("move", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("patch", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileWrite;
        }

        if (rawToolName.Contains("shell", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("bash", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("exec", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("command", StringComparison.OrdinalIgnoreCase)
            || rawToolName.Contains("terminal", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.ShellExec;
        }

        if (rawToolName.Contains("fetch", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebFetch;
        }

        return CanonicalToolKind.Unknown;
    }

    /// <summary>
    /// Negotiates effective <see cref="AgentCapabilities"/> from an ACP <c>initialize</c> response payload.
    /// </summary>
    /// <param name="initializeResult">The <c>result</c> JSON element returned by <c>initialize</c>.</param>
    /// <returns>The negotiated capabilities.</returns>
    protected virtual AgentCapabilities NegotiateCapabilities(JsonElement initializeResult)
    {
        if (initializeResult.ValueKind != JsonValueKind.Object
            || !initializeResult.TryGetProperty("agentCapabilities"u8, out JsonElement agentCaps)
            || agentCaps.ValueKind != JsonValueKind.Object)
        {
            return _staticCapabilities;
        }

        bool supportsImages = _staticCapabilities.SupportsImages;
        bool supportsAudio = _staticCapabilities.SupportsAudio;
        if (TryGetObject(agentCaps, "promptCapabilities"u8, "prompt_capabilities"u8, out JsonElement promptCaps))
        {
            supportsImages = GetOptionalBool(promptCaps, "image"u8) ?? supportsImages;
            supportsAudio = GetOptionalBool(promptCaps, "audio"u8) ?? supportsAudio;
        }

        bool supportsHttpMcp = _staticCapabilities.SupportsHttpMcp;
        if (TryGetObject(agentCaps, "mcpCapabilities"u8, "mcp_capabilities"u8, out JsonElement mcpCaps))
        {
            supportsHttpMcp = GetOptionalBool(mcpCaps, "http"u8) ?? supportsHttpMcp;
        }

        bool? loadSession = GetOptionalBool(agentCaps, "loadSession"u8) ?? GetOptionalBool(agentCaps, "load_session"u8);
        bool supportsResume = _staticCapabilities.SupportsResume;
        bool supportsFork = _staticCapabilities.SupportsFork;

        if (TryGetObject(agentCaps, "sessionCapabilities"u8, "session_capabilities"u8, out JsonElement sessionCaps))
        {
            supportsResume = HasProperty(sessionCaps, "resume"u8)
                || HasProperty(sessionCaps, "load"u8)
                || (loadSession ?? false);
            supportsFork = HasProperty(sessionCaps, "fork"u8);
            _supportsSessionClose = HasProperty(sessionCaps, "close"u8);
        }
        else if (loadSession.HasValue)
        {
            supportsResume = loadSession.Value;
        }

        return _staticCapabilities with
        {
            SupportsResume = supportsResume,
            SupportsFork = supportsFork,
            SupportsImages = supportsImages,
            SupportsAudio = supportsAudio,
            SupportsHttpMcp = supportsHttpMcp,
        };
    }

    /// <summary>
    /// Optional provider hook for extracting custom events from ACP notifications.
    /// </summary>
    /// <param name="method">The notification method name.</param>
    /// <param name="parameters">The notification <c>params</c> JSON element.</param>
    /// <param name="sourceLine">The 1-based stdout line number.</param>
    /// <param name="readAtUtc">UTC timestamp when the line was read.</param>
    /// <param name="events">Output event collection.</param>
    /// <returns><see langword="true"/> if provider-specific events were extracted; otherwise <see langword="false"/>.</returns>
    protected virtual bool TryExtractProviderEvents(
        string method,
        JsonElement parameters,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events) => false;

    /// <summary>
    /// Formats a deterministic event idempotency identifier.
    /// </summary>
    /// <param name="sourceLine">The 1-based stdout line number.</param>
    /// <param name="index">The 0-based event index within the line.</param>
    /// <returns>The deterministic event identifier.</returns>
    protected string NextEventId(ulong sourceLine, int index) => string.Create(
        CultureInfo.InvariantCulture,
        $"{_spec.SessionId.Value}:a{_spec.AgentEpoch}:L{sourceLine}:{index}");

    internal void StartInitialize()
    {
        _phase = ConnectionPhase.Initializing;
        CancellationToken initToken = ReplaceHandshakeTimeout();
        Task<JsonElement> initTask = _rpc.SendRequestAsync("initialize", WriteInitializeParams, initToken);
        ObserveFaults(initTask);
        _initializeTask = initTask;
    }

    internal async ValueTask<ReadOnlyMemory<byte>> HandleInboundRequestAsync(
        string method,
        JsonElement parameters,
        CancellationToken ct)
    {
        if (!string.Equals(method, "session/request_permission", StringComparison.Ordinal))
        {
            throw new JsonRpcException(
                new JsonRpcError(MethodNotFoundErrorCode, $"Method '{method}' is not supported."),
                method);
        }

        string rawToolName = ExtractPermissionToolName(parameters);
        string requestId = ExtractPermissionRequestId(parameters);
        string inputJson = ExtractPermissionInputJson(parameters);
        JsonElement toolCall = parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("toolCall"u8, out JsonElement tc)
            && tc.ValueKind == JsonValueKind.Object
            ? tc
            : default;
        CanonicalToolKind canonicalKind = ClassifyPermissionToolCall(toolCall, rawToolName);

        ToolPermissionDecision decision = await _permissionCallback
            .EvaluateAsync(new ToolPermissionRequest(requestId, rawToolName, canonicalKind, inputJson), ct)
            .ConfigureAwait(false);

        string preferredKind = decision.Allowed ? "allow_once" : "reject_once";
        string optionId = SelectPermissionOptionId(parameters, preferredKind);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("outcome"u8);
            writer.WriteStartObject();
            writer.WriteString("outcome"u8, "selected"u8);
            writer.WriteString("optionId"u8, optionId);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    internal ValueTask HandleNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        List<AgentEvent>? events = _activeNotificationEvents;
        if (events is null)
        {
            return ValueTask.CompletedTask;
        }

        if (string.Equals(method, "session/update", StringComparison.Ordinal))
        {
            HandleSessionUpdate(parameters, _activeSourceLine, _activeReadAtUtc, events);
        }

        TryExtractProviderEvents(method, parameters, _activeSourceLine, _activeReadAtUtc, events);
        return ValueTask.CompletedTask;
    }

    private async ValueTask HandleInitializeCompletedAsync(
        Task<JsonElement> initTask,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        JsonElement result;
        try
        {
            result = await initTask.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DisposeHandshakeTimeout();
            _phase = ConnectionPhase.Failed;
            EmitErrorNotice(events, lineNumber, readAtUtc, "initialize", ex);
            return;
        }

        _negotiatedCapabilities = NegotiateCapabilities(result);
        _agentVersion = ExtractAgentVersion(result);
        _phase = ConnectionPhase.OpeningSession;

        (string method, Action<Utf8JsonWriter> writeParams) = BuildSessionOpenRequest();
        CancellationToken openToken = ReplaceHandshakeTimeout();
        Task<JsonElement> openTask = _rpc.SendRequestAsync(method, writeParams, openToken);
        ObserveFaults(openTask);
        _sessionOpenTask = openTask;
    }

    private async ValueTask HandleSessionOpenCompletedAsync(
        Task<JsonElement> openTask,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        JsonElement result;
        try
        {
            result = await openTask.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DisposeHandshakeTimeout();
            _phase = ConnectionPhase.Failed;
            EmitErrorNotice(events, lineNumber, readAtUtc, "session_open", ex);
            return;
        }

        string? sessionId = ExtractOpenedSessionId(result);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _vendorSessionId = sessionId;
        }

        if (_spec.Mode == StartMode.Fork && RequiresPostForkSessionLoad && !string.IsNullOrWhiteSpace(_vendorSessionId))
        {
            _phase = ConnectionPhase.LoadingForkedSession;
            CancellationToken loadToken = ReplaceHandshakeTimeout();
            Task<JsonElement> loadTask = _rpc.SendRequestAsync(
                "session/load",
                writer => WriteSessionOpenParams(writer, _vendorSessionId, includeMeta: false),
                loadToken);
            ObserveFaults(loadTask);
            _sessionOpenTask = loadTask;
            return;
        }

        CompleteSessionOpen(lineNumber, readAtUtc, events);
    }

    private async ValueTask HandlePostForkSessionLoadCompletedAsync(
        Task<JsonElement> loadTask,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        try
        {
            _ = await loadTask.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DisposeHandshakeTimeout();
            _phase = ConnectionPhase.Failed;
            EmitErrorNotice(events, lineNumber, readAtUtc, "session_load", ex);
            return;
        }

        CompleteSessionOpen(lineNumber, readAtUtc, events);
    }

    private void CompleteSessionOpen(ulong lineNumber, DateTimeOffset readAtUtc, List<AgentEvent> events)
    {
        _hasOpenedSession = true;
        IReadOnlyList<KeyValuePair<string, string>> configOptions = GetInitialSessionConfigOptions(_spec);
        if (configOptions.Count == 0)
        {
            DisposeHandshakeTimeout();
            TransitionToReady(lineNumber, readAtUtc, events);
            return;
        }

        _phase = ConnectionPhase.ConfiguringSession;
        CancellationToken configToken = ReplaceHandshakeTimeout();
        foreach (KeyValuePair<string, string> kvp in configOptions)
        {
            string configId = kvp.Key;
            string value = kvp.Value;
            Task<JsonElement> configTask = _rpc.SendRequestAsync(
                "session/set_config_option",
                writer => WriteSetConfigOptionParams(writer, _vendorSessionId, configId, value),
                configToken);
            ObserveFaults(configTask);
            _pendingConfigTasks.Add(configTask);
        }
    }

    private async ValueTask HandleSessionConfigureProgressAsync(
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        if (_pendingConfigTasks.Count == 0)
        {
            return;
        }

        // Wait on the completing RPC task so async continuations finish deterministically even for out-of-order replies.
        Task<JsonElement> completed = await Task.WhenAny(_pendingConfigTasks).ConfigureAwait(false);
        _pendingConfigTasks.Remove(completed);

        try
        {
            _ = await completed.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DisposeHandshakeTimeout();
            _phase = ConnectionPhase.Failed;
            _pendingConfigTasks.Clear();
            events.Add(new NoticeEvent
            {
                SessionId = _spec.SessionId,
                JournalEpoch = DefaultJournalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = _timeProvider.GetUtcNow(),
                EventId = NextEventId(lineNumber, events.Count),
                Level = "error",
                Code = "acp.session_config_failed",
                Message = ex.Message,
            });
            return;
        }

        if (_pendingConfigTasks.Count == 0)
        {
            DisposeHandshakeTimeout();
            TransitionToReady(lineNumber, readAtUtc, events);
        }
    }

    private void TransitionToReady(ulong lineNumber, DateTimeOffset readAtUtc, List<AgentEvent> events)
    {
        _phase = ConnectionPhase.Ready;

        events.Add(new AgentProcessEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            Phase = "ready",
            VendorSessionId = _vendorSessionId,
            AgentVersion = _agentVersion,
        });

        FlushNextQueuedPrompt();
    }

    private async ValueTask HandlePromptCompletedAsync(
        Task<JsonElement> promptTask,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        string turnId = _activeTurnId ?? $"turn-{_turnCounter}";
        string? promptKey = _activePromptKey;
        long durationMs = ComputeDurationMs(_turnStartedAtUtc, readAtUtc);
        bool wasYielded = _turnYielded;
        bool wasCancelled = _turnCancelled;

        EmitFinalizedTurnItems(events, lineNumber, readAtUtc, turnId);

        (TurnOutcome outcome, string? stopReason) = await ResolvePromptCompletionAsync(
            promptTask,
            turnId,
            wasYielded,
            wasCancelled,
            lineNumber,
            readAtUtc,
            events).ConfigureAwait(false);

        events.Add(new TurnEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            TurnId = turnId,
            IsCompleted = true,
            PromptKey = promptKey,
            Outcome = outcome,
            StopReason = stopReason,
            DurationMs = durationMs,
        });

        ClearTurnState();
        FlushNextQueuedPrompt();
    }

    private async ValueTask<(TurnOutcome Outcome, string? StopReason)> ResolvePromptCompletionAsync(
        Task<JsonElement> promptTask,
        string turnId,
        bool wasYielded,
        bool wasCancelled,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        JsonElement result;
        try
        {
            result = await promptTask.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (TurnOutcome.Interrupted, "cancelled");
        }
        catch (JsonRpcException rpcEx)
        {
            return wasCancelled
                ? (TurnOutcome.Interrupted, "cancelled")
                : (IsQuotaError(rpcEx.Error) ? TurnOutcome.QuotaLimit : TurnOutcome.Error, rpcEx.Error.Message);
        }
        catch (Exception ex)
        {
            return wasCancelled
                ? (TurnOutcome.Interrupted, "cancelled")
                : (TurnOutcome.Error, ex.Message);
        }

        string? stopReason = result.ValueKind == JsonValueKind.Object ? GetString(result, "stopReason"u8) : null;
        if (TryExtractUsage(result, turnId, isTurnTotal: true, lineNumber, readAtUtc, events.Count, out UsageObservedEvent? usage))
        {
            events.Add(usage!);
        }

        if (wasYielded)
        {
            return (TurnOutcome.Yielded, stopReason ?? "yield");
        }

        if (wasCancelled || string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return (TurnOutcome.Interrupted, stopReason ?? "cancelled");
        }

        if (string.Equals(stopReason, "max_tokens", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stopReason, "max_turn_requests", StringComparison.OrdinalIgnoreCase))
        {
            return (TurnOutcome.MaxTurns, stopReason);
        }

        return (TurnOutcome.Success, stopReason ?? "end_turn");
    }

    private void HandleSessionUpdate(
        JsonElement parameters,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("update"u8, out JsonElement update)
            || update.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string? updateType = GetString(update, "sessionUpdate"u8);
        string turnId = _activeTurnId ?? "turn-0";
        switch (updateType)
        {
            case "agent_message_chunk":
                EmitMessageChunk(update, turnId, lineNumber, readAtUtc, events);
                break;
            case "agent_thought_chunk":
                EmitThoughtChunk(update, turnId, lineNumber, readAtUtc, events);
                break;
            case "tool_call":
                EmitToolCall(update, lineNumber, readAtUtc, events);
                break;
            case "tool_call_update":
                EmitToolCallUpdate(update, lineNumber, readAtUtc, events);
                break;
            case "usage_update" when TryExtractUsage(update, turnId, isTurnTotal: false, lineNumber, readAtUtc, events.Count, out UsageObservedEvent? usage):
                events.Add(usage!);
                break;
        }
    }

    private void EmitMessageChunk(JsonElement update, string turnId, ulong lineNumber, DateTimeOffset readAtUtc, List<AgentEvent> events)
    {
        string? text = ExtractChunkText(update);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        string accepted = AppendBounded(_assistantTextBuilder, text, ref _assistantOutputTruncated, "assistant", lineNumber, readAtUtc, events);
        if (accepted.Length == 0)
        {
            return;
        }

        events.Add(new ContentDeltaEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            ItemId = $"{turnId}:assistant",
            ByteOffset = _assistantByteOffset,
            DeltaText = accepted,
        });
        _assistantByteOffset += (ulong)Encoding.UTF8.GetByteCount(accepted);
    }

    private void EmitThoughtChunk(JsonElement update, string turnId, ulong lineNumber, DateTimeOffset readAtUtc, List<AgentEvent> events)
    {
        string? text = ExtractChunkText(update);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        string accepted = AppendBounded(_thinkingTextBuilder, text, ref _thinkingOutputTruncated, "thinking", lineNumber, readAtUtc, events);
        if (accepted.Length == 0)
        {
            return;
        }

        events.Add(new TranscriptItemEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            ItemId = $"{turnId}:thinking",
            Kind = "thinking",
            IsCompleted = false,
            Text = accepted,
        });
    }

    private string AppendBounded(
        StringBuilder builder,
        string text,
        ref bool truncated,
        string streamName,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        List<AgentEvent> events)
    {
        if (truncated)
        {
            return string.Empty;
        }

        int limit = MaxTurnOutputBytes > 0 ? MaxTurnOutputBytes : DefaultMaxTurnOutputBytes;
        int remaining = limit - builder.Length;
        if (remaining <= 0)
        {
            truncated = true;
            EmitOutputLimitNotice(events, lineNumber, readAtUtc, streamName, limit);
            return string.Empty;
        }

        if (text.Length <= remaining)
        {
            builder.Append(text);
            return text;
        }

        int safeLength = remaining < text.Length && char.IsHighSurrogate(text[remaining - 1])
            ? remaining - 1
            : remaining;
        string slice = safeLength > 0 ? text[..safeLength] : string.Empty;
        builder.Append(slice);
        truncated = true;
        EmitOutputLimitNotice(events, lineNumber, readAtUtc, streamName, limit);
        return slice;
    }

    private void EmitOutputLimitNotice(
        List<AgentEvent> events,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        string streamName,
        int limit)
    {
        events.Add(new NoticeEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            Level = "warning",
            Code = "acp.output_limit_exceeded",
            Message = $"ACP {streamName} output exceeded limit ({limit} characters) and was truncated.",
        });
    }

    private void EmitToolCall(JsonElement update, ulong lineNumber, DateTimeOffset readAtUtc, List<AgentEvent> events)
    {
        string toolCallId = GetString(update, "toolCallId"u8) ?? GetString(update, "id"u8) ?? "unknown";
        string toolName = ExtractToolCallName(update) ?? "unknown";
        _toolNamesByCallId[toolCallId] = toolName;
        string? inputJson = update.TryGetProperty("rawInput"u8, out JsonElement rawInput)
            ? rawInput.GetRawText()
            : null;

        events.Add(new TranscriptItemEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            ItemId = $"tool_call:{toolCallId}",
            Kind = "tool_call",
            IsCompleted = true,
            ToolName = toolName,
            ToolInputJson = inputJson,
            ToolCallId = toolCallId,
        });
    }

    private void EmitToolCallUpdate(JsonElement update, ulong lineNumber, DateTimeOffset readAtUtc, List<AgentEvent> events)
    {
        string? status = GetString(update, "status"u8);
        bool isCompleted = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
        bool isFailed = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);
        bool isCancelled = string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);
        if (!isCompleted && !isFailed && !isCancelled)
        {
            return;
        }

        string toolCallId = GetString(update, "toolCallId"u8) ?? GetString(update, "id"u8) ?? "unknown";
        string? toolName = GetString(update, "name"u8)
            ?? GetString(update, "title"u8)
            ?? (_toolNamesByCallId.TryGetValue(toolCallId, out string? cached) ? cached : null);
        _toolNamesByCallId.Remove(toolCallId);
        string? outputText = ExtractToolOutputText(update);
        if (outputText is not null && outputText.Contains(YieldWaitMarker, StringComparison.Ordinal))
        {
            _turnYielded = true;
        }

        events.Add(new TranscriptItemEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            ItemId = $"tool_result:{toolCallId}",
            Kind = "tool_result",
            IsCompleted = true,
            Text = outputText,
            ToolName = toolName,
            ToolCallId = toolCallId,
            IsError = isFailed || isCancelled,
        });
    }

    private (string Method, Action<Utf8JsonWriter> WriteParams) BuildSessionOpenRequest()
    {
        return _spec.Mode switch
        {
            StartMode.Resume => ("session/resume", writer => WriteSessionOpenParams(writer, _spec.VendorSessionId, includeMeta: false)),
            StartMode.Fork => (ForkRpcMethod, writer => WriteForkSessionParams(writer, _spec)),
            _ => ("session/new", writer => WriteSessionOpenParams(writer, sessionId: null, includeMeta: true)),
        };
    }

    private void WriteSessionOpenParams(Utf8JsonWriter writer, string? sessionId, bool includeMeta)
    {
        writer.WriteStartObject();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            writer.WriteString("sessionId"u8, sessionId);
        }

        writer.WriteString("cwd"u8, _spec.WorkingDirectory);
        writer.WritePropertyName("mcpServers"u8);
        WriteSortedMcpServers(writer, _spec.McpServers);

        if (includeMeta)
        {
            WriteSessionOpenMeta(writer, _spec);
        }

        writer.WriteEndObject();
    }

    private static void WriteSortedMcpServers(Utf8JsonWriter writer, IReadOnlyList<McpServerConfig> servers)
    {
        writer.WriteStartArray();
        if (servers.Count > 0)
        {
            McpServerConfig[] sorted = [.. servers.OrderBy(static s => s.Name, StringComparer.Ordinal)];
            foreach (McpServerConfig server in sorted)
            {
                writer.WriteStartObject();
                switch (server.Transport)
                {
                    case McpTransportKind.StreamableHttp:
                        writer.WriteString("type"u8, "http"u8);
                        writer.WriteString("name"u8, server.Name);
                        writer.WriteString("url"u8, server.Endpoint?.ToString() ?? string.Empty);
                        writer.WritePropertyName("headers"u8);
                        WriteSortedKeyValuePairs(writer, server.Headers);
                        break;
                    case McpTransportKind.LegacySse:
                        writer.WriteString("type"u8, "sse"u8);
                        writer.WriteString("name"u8, server.Name);
                        writer.WriteString("url"u8, server.Endpoint?.ToString() ?? string.Empty);
                        writer.WritePropertyName("headers"u8);
                        WriteSortedKeyValuePairs(writer, server.Headers);
                        break;
                    case McpTransportKind.Stdio:
                        writer.WriteString("name"u8, server.Name);
                        writer.WriteString("command"u8, server.Command ?? string.Empty);
                        writer.WritePropertyName("args"u8);
                        writer.WriteStartArray();
                        foreach (string arg in server.Args)
                        {
                            writer.WriteStringValue(arg);
                        }

                        writer.WriteEndArray();
                        writer.WritePropertyName("env"u8);
                        WriteSortedKeyValuePairs(writer, server.Env);
                        break;
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteSortedKeyValuePairs(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> pairs)
    {
        writer.WriteStartArray();
        foreach (KeyValuePair<string, string> kvp in pairs.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("name"u8, kvp.Key);
            writer.WriteString("value"u8, kvp.Value);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private void FlushNextQueuedPrompt()
    {
        if (_phase != ConnectionPhase.Ready || _activePromptTask is not null || _pendingPrompts.Count == 0)
        {
            return;
        }

        QueuedPrompt next = _pendingPrompts.Dequeue();
        DispatchPrompt(next.Prompt, next.SendKey, _connectionCts.Token);
    }

    private void DispatchPrompt(PromptInput prompt, string sendKey, CancellationToken ct)
    {
        long turnSeq = Interlocked.Increment(ref _turnCounter);
        string turnId = string.IsNullOrWhiteSpace(sendKey)
            ? string.Create(CultureInfo.InvariantCulture, $"turn-{turnSeq}")
            : sendKey;

        _activeTurnId = turnId;
        _activePromptKey = sendKey;
        _turnStartedAtUtc = _timeProvider.GetUtcNow();
        _assistantTextBuilder.Clear();
        _thinkingTextBuilder.Clear();
        _assistantByteOffset = 0;
        _turnYielded = false;
        _turnCancelled = false;
        _assistantOutputTruncated = false;
        _thinkingOutputTruncated = false;

        Task<JsonElement> promptTask = _rpc.SendRequestAsync(
            "session/prompt",
            writer => WritePromptParams(writer, _vendorSessionId, prompt),
            ct.CanBeCanceled ? ct : _connectionCts.Token);
        ObserveFaults(promptTask);
        _activePromptTask = promptTask;
    }

    private static void ObserveFaults(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void WriteSetConfigOptionParams(
        Utf8JsonWriter writer,
        string sessionId,
        string configId,
        string value)
    {
        writer.WriteStartObject();
        writer.WriteString("sessionId"u8, sessionId);
        writer.WriteString("configId"u8, configId);
        writer.WriteString("value"u8, value);
        writer.WriteEndObject();
    }

    private static void WriteInitializeParams(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("protocolVersion"u8, ProtocolVersion);
        writer.WritePropertyName("clientCapabilities"u8);
        writer.WriteStartObject();
        writer.WriteEndObject();
        writer.WritePropertyName("clientInfo"u8);
        writer.WriteStartObject();
        writer.WriteString("name"u8, ClientName);
        writer.WriteString("version"u8, ClientVersion);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WritePromptParams(Utf8JsonWriter writer, string sessionId, PromptInput prompt)
    {
        writer.WriteStartObject();
        writer.WriteString("sessionId"u8, sessionId);
        writer.WritePropertyName("prompt"u8);
        writer.WriteStartArray();
        foreach (PromptContentBlock block in prompt.Blocks)
        {
            writer.WriteStartObject();
            switch (block)
            {
                case TextContentBlock text:
                    writer.WriteString("type"u8, "text"u8);
                    writer.WriteString("text"u8, text.Text);
                    break;
                case ImageContentBlock image:
                    writer.WriteString("type"u8, "image"u8);
                    writer.WriteString("mimeType"u8, image.MediaType);
                    writer.WriteString("data"u8, image.Base64Data);
                    break;
                case AudioContentBlock audio:
                    writer.WriteString("type"u8, "audio"u8);
                    writer.WriteString("mimeType"u8, audio.MediaType);
                    writer.WriteString("data"u8, audio.Base64Data);
                    break;
                case EmbeddedContextBlock embedded:
                    writer.WriteString("type"u8, "resource"u8);
                    writer.WritePropertyName("resource"u8);
                    writer.WriteStartObject();
                    writer.WriteString("uri"u8, embedded.Uri);
                    writer.WriteString("mimeType"u8, embedded.MediaType);
                    writer.WriteString("text"u8, embedded.Text);
                    writer.WriteEndObject();
                    break;
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private void EmitFinalizedTurnItems(List<AgentEvent> events, ulong lineNumber, DateTimeOffset readAtUtc, string turnId)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_thinkingTextBuilder.Length > 0)
        {
            events.Add(new TranscriptItemEvent
            {
                SessionId = _spec.SessionId,
                JournalEpoch = DefaultJournalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = now,
                EventId = NextEventId(lineNumber, events.Count),
                ItemId = $"{turnId}:thinking",
                Kind = "thinking",
                IsCompleted = true,
                Text = _thinkingTextBuilder.ToString(),
            });
        }

        if (_assistantTextBuilder.Length > 0)
        {
            events.Add(new TranscriptItemEvent
            {
                SessionId = _spec.SessionId,
                JournalEpoch = DefaultJournalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = now,
                EventId = NextEventId(lineNumber, events.Count),
                ItemId = $"{turnId}:assistant",
                Kind = "assistant_text",
                IsCompleted = true,
                Text = _assistantTextBuilder.ToString(),
            });
        }
    }

    private void EmitErrorNotice(
        List<AgentEvent> events,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        string stage,
        Exception? exception)
    {
        string code = exception is JsonRpcException rpcEx && rpcEx.Error.Code == AuthOrQuotaErrorCode
            ? "acp.auth_or_quota_error"
            : $"acp.{stage}_failed";

        events.Add(new NoticeEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, events.Count),
            Level = "error",
            Code = code,
            Message = exception?.Message ?? $"ACP {stage} failed.",
        });
    }

    private void ClearTurnState()
    {
        _activePromptTask = null;
        _activeTurnId = null;
        _activePromptKey = null;
        _assistantTextBuilder.Clear();
        _thinkingTextBuilder.Clear();
        _toolNamesByCallId.Clear();
        _assistantByteOffset = 0;
        _turnYielded = false;
        _turnCancelled = false;
        _assistantOutputTruncated = false;
        _thinkingOutputTruncated = false;
    }

    private CancellationToken ReplaceHandshakeTimeout()
    {
        DisposeHandshakeTimeout();
        if (HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout == Timeout.InfiniteTimeSpan)
        {
            return _connectionCts.Token;
        }

        CancellationTokenSource timeoutCts = new(HandshakeTimeout, _timeProvider);
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_connectionCts.Token, timeoutCts.Token);
        _handshakeTimeoutCts = timeoutCts;
        _handshakeLinkedCts = linkedCts;
        return linkedCts.Token;
    }

    private void DisposeHandshakeTimeout()
    {
        Interlocked.Exchange(ref _handshakeLinkedCts, null)?.Dispose();
        Interlocked.Exchange(ref _handshakeTimeoutCts, null)?.Dispose();
    }

    // Maps cacheWrite5mTokens/cacheWriteTokens/cachedWriteTokens/cacheCreationTokens/cache_creation_input_tokens
    // into CacheWrite5mTokens because generic ACP payloads rarely distinguish 5m vs 1h cache-creation TTLs.
    private bool TryExtractUsage(
        JsonElement container,
        string turnId,
        bool isTurnTotal,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex,
        out UsageObservedEvent? usageEvent)
    {
        usageEvent = null;
        if (container.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        JsonElement usage = ResolveUsageElement(container);
        ulong inputTokens = GetOptionalUInt64(usage, "inputTokens"u8)
            ?? GetOptionalUInt64(usage, "input_tokens"u8)
            ?? GetOptionalUInt64(usage, "used"u8)
            ?? 0;
        // Note: thoughtTokens/reasoningTokens are subsets of outputTokens on agy 1.6.3 and grok 1.0.116; do not double-count.
        ulong outputTokens = GetOptionalUInt64(usage, "outputTokens"u8)
            ?? GetOptionalUInt64(usage, "output_tokens"u8)
            ?? 0;
        ulong cacheReadTokens = GetOptionalUInt64(usage, "cacheReadTokens"u8)
            ?? GetOptionalUInt64(usage, "cachedReadTokens"u8)
            ?? GetOptionalUInt64(usage, "cache_read_input_tokens"u8)
            ?? 0;
        ulong cacheWrite5m = GetOptionalUInt64(usage, "cacheWrite5mTokens"u8)
            ?? GetOptionalUInt64(usage, "cacheWriteTokens"u8)
            ?? GetOptionalUInt64(usage, "cachedWriteTokens"u8)
            ?? GetOptionalUInt64(usage, "cacheCreationTokens"u8)
            ?? GetOptionalUInt64(usage, "cache_creation_input_tokens"u8)
            ?? 0;
        ulong contextWindow = GetOptionalUInt64(usage, "contextWindowTokens"u8)
            ?? GetOptionalUInt64(usage, "size"u8)
            ?? 0;
        decimal? costUsd = ExtractCostUsd(usage);

        if (inputTokens == 0 && outputTokens == 0 && cacheReadTokens == 0 && cacheWrite5m == 0 && contextWindow == 0 && !costUsd.HasValue)
        {
            return false;
        }

        usageEvent = new UsageObservedEvent
        {
            SessionId = _spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
            EventId = NextEventId(lineNumber, eventIndex),
            TurnId = turnId,
            Model = GetString(usage, "model"u8) ?? _spec.Model ?? "unknown",
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CacheReadTokens = cacheReadTokens,
            CacheWrite5mTokens = cacheWrite5m,
            ContextWindowTokens = contextWindow,
            EstimatedCostUsd = costUsd,
            IsTurnTotal = isTurnTotal,
        };
        return true;
    }

    private static JsonElement ResolveUsageElement(JsonElement container)
    {
        if (container.TryGetProperty("usage"u8, out JsonElement nestedUsage) && nestedUsage.ValueKind == JsonValueKind.Object)
        {
            return nestedUsage;
        }

        if (container.TryGetProperty("_meta"u8, out JsonElement meta) && meta.ValueKind == JsonValueKind.Object)
        {
            if (meta.TryGetProperty("turnUsage"u8, out JsonElement turnUsage) && turnUsage.ValueKind == JsonValueKind.Object)
            {
                return turnUsage;
            }

            if (meta.TryGetProperty("usage"u8, out JsonElement metaUsage) && metaUsage.ValueKind == JsonValueKind.Object)
            {
                return metaUsage;
            }
        }

        return container;
    }

    private static decimal? ExtractCostUsd(JsonElement usage)
    {
        if (usage.TryGetProperty("cost"u8, out JsonElement costElement)
            && costElement.ValueKind == JsonValueKind.Object
            && costElement.TryGetProperty("amount"u8, out JsonElement amountElement)
            && amountElement.TryGetDecimal(out decimal parsedAmount))
        {
            return parsedAmount;
        }

        if (usage.TryGetProperty("costUsdTicks"u8, out JsonElement ticksElement)
            && ticksElement.ValueKind == JsonValueKind.Number
            && ticksElement.TryGetDecimal(out decimal ticks))
        {
            // Verified on grok 1.0.116 (17-sessions.md:342): 10^10 ticks per USD.
            return ticks / 10_000_000_000m;
        }

        return usage.TryGetProperty("estimatedCostUsd"u8, out JsonElement directCost)
            && directCost.TryGetDecimal(out decimal parsedDirect)
            ? parsedDirect
            : null;
    }

    private string ExtractPermissionRequestId(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            if (parameters.TryGetProperty("toolCall"u8, out JsonElement toolCall)
                && toolCall.ValueKind == JsonValueKind.Object)
            {
                string? toolCallId = GetString(toolCall, "toolCallId"u8) ?? GetString(toolCall, "id"u8);
                if (!string.IsNullOrWhiteSpace(toolCallId))
                {
                    return toolCallId;
                }
            }

            string? reqId = GetString(parameters, "requestId"u8);
            if (!string.IsNullOrWhiteSpace(reqId))
            {
                return reqId;
            }
        }

        long id = Interlocked.Increment(ref _permissionCounter);
        return string.Create(CultureInfo.InvariantCulture, $"perm-{id}");
    }

    private string ExtractPermissionToolName(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            if (parameters.TryGetProperty("toolCall"u8, out JsonElement toolCall)
                && toolCall.ValueKind == JsonValueKind.Object)
            {
                return ExtractToolCallName(toolCall) ?? "unknown";
            }

            return GetString(parameters, "toolName"u8) ?? GetString(parameters, "title"u8) ?? "unknown";
        }

        return "unknown";
    }

    private static string ExtractPermissionInputJson(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("toolCall"u8, out JsonElement toolCall)
            && toolCall.ValueKind == JsonValueKind.Object
            && toolCall.TryGetProperty("rawInput"u8, out JsonElement rawInput))
        {
            return rawInput.GetRawText();
        }

        return "{}";
    }

    private static string SelectPermissionOptionId(JsonElement parameters, string targetKind)
    {
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("options"u8, out JsonElement options)
            && options.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement option in options.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? kind = GetString(option, "kind"u8);
                string? optionId = GetString(option, "optionId"u8);
                if (!string.IsNullOrWhiteSpace(optionId)
                    && (string.Equals(kind, targetKind, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(optionId, targetKind, StringComparison.OrdinalIgnoreCase)))
                {
                    return optionId;
                }
            }
        }

        return targetKind;
    }

    private static string? ExtractAgentVersion(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (result.TryGetProperty("agentInfo"u8, out JsonElement agentInfo)
            && agentInfo.ValueKind == JsonValueKind.Object)
        {
            string? version = GetString(agentInfo, "version"u8);
            if (!string.IsNullOrWhiteSpace(version))
            {
                return version;
            }
        }

        if (result.TryGetProperty("_meta"u8, out JsonElement meta)
            && meta.ValueKind == JsonValueKind.Object)
        {
            string? version = GetString(meta, "agentVersion"u8);
            if (!string.IsNullOrWhiteSpace(version))
            {
                return version;
            }
        }

        return null;
    }

    private static string? ExtractChunkText(JsonElement update)
    {
        if (update.TryGetProperty("content"u8, out JsonElement content) && content.ValueKind == JsonValueKind.Object)
        {
            string? text = GetString(content, "text"u8);
            if (text is not null)
            {
                return text;
            }
        }

        return GetString(update, "text"u8);
    }

    private static string? ExtractToolOutputText(JsonElement update)
    {
        if (update.TryGetProperty("rawOutput"u8, out JsonElement rawOutput))
        {
            return rawOutput.ValueKind == JsonValueKind.String
                ? rawOutput.GetString()
                : rawOutput.GetRawText();
        }

        if (update.TryGetProperty("content"u8, out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            StringBuilder sb = new();
            foreach (JsonElement item in content.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? text = ExtractChunkText(item);
                if (!string.IsNullOrEmpty(text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return null;
    }

    private static bool IsQuotaError(JsonRpcError error)
    {
        if (error.Code == AuthOrQuotaErrorCode
            && (error.Message.Contains("quota", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("429", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("limit exceeded", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("resource exhausted", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("resource_exhausted", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static CanonicalToolKind ClassifySearchToolKind(string rawToolName) =>
        rawToolName.Contains("web", StringComparison.OrdinalIgnoreCase)
            ? CanonicalToolKind.WebSearch
            : CanonicalToolKind.FileSearch;

    private static long ComputeDurationMs(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        long ms = (long)(endUtc - startUtc).TotalMilliseconds;
        return ms < 0 ? 0 : ms;
    }

    private static bool TryGetObject(
        JsonElement parent,
        ReadOnlySpan<byte> camelCase,
        ReadOnlySpan<byte> snakeCase,
        out JsonElement obj)
    {
        if (parent.TryGetProperty(camelCase, out obj) && obj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (parent.TryGetProperty(snakeCase, out obj) && obj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        obj = default;
        return false;
    }

    private static bool HasProperty(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.False;

    private static bool? GetOptionalBool(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static ulong? GetOptionalUInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetUInt64(out ulong parsed)
            ? parsed
            : null;

    private static string? GetString(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private enum ConnectionPhase
    {
        Uninitialized = 0,
        Initializing = 1,
        OpeningSession = 2,
        LoadingForkedSession = 3,
        ConfiguringSession = 4,
        Ready = 5,
        Failed = 6,
        Closed = 7,
    }

    private sealed record QueuedPrompt(PromptInput Prompt, string SendKey);
}
