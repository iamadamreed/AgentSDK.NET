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
/// <see cref="ResolveUsageElement"/>, and <see cref="TryExtractProviderEvents"/>.
/// </para>
/// </remarks>
public abstract class AcpHarnessConnectionBase : IHarnessConnection, IDisposable
{
    private const string YieldWaitMarker = "__YIELD_WAIT__";
    private const string DefaultJournalEpoch = "acp";
    private const int MethodNotFoundErrorCode = -32601;
    private const int MaxQueuedPrompts = 16;
    private const int DefaultMaxTurnOutputBytes = 8 * 1024 * 1024;
    private const string DefaultAssistantItemId = "turn-0:assistant";
    private const string DefaultThinkingItemId = "turn-0:thinking";

    private static readonly SearchValues<string> s_fileReadTerms = SearchValues.Create(
        ["read", "view"],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> s_fileSearchTerms = SearchValues.Create(
        ["search", "grep", "glob", "find"],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> s_fileWriteTerms = SearchValues.Create(
        ["write", "edit", "delete", "move", "patch"],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> s_shellExecTerms = SearchValues.Create(
        ["shell", "bash", "exec", "command", "terminal"],
        StringComparison.OrdinalIgnoreCase);

    private readonly HarnessStartSpec _spec;
    private readonly JsonRpcConnection _rpc;
    private readonly IRuntimePermissionCallback _permissionCallback;
    private readonly AgentCapabilities _staticCapabilities;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _connectionCts = new();
    private readonly List<Task<JsonElement>> _pendingConfigTasks = [];
    private readonly Queue<QueuedPrompt> _pendingPrompts = new();
    private readonly Dictionary<string, string> _toolNamesByCallId = new(StringComparer.Ordinal);
    private readonly StringBuilder _assistantTextBuilder = new();
    private readonly StringBuilder _thinkingTextBuilder = new();
    private readonly LazyEventList _lazyNotificationEvents = new();

    private CancellationTokenSource? _handshakeTimeoutCts;
    private CancellationTokenSource? _handshakeLinkedCts;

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
    private string _activeAssistantItemId = DefaultAssistantItemId;
    private string _activeThinkingItemId = DefaultThinkingItemId;
    private string? _activePromptKey;
    private DateTimeOffset _turnStartedAtUtc;
    private ulong _assistantByteOffset;
    private ulong _thinkingByteOffset;
    private bool _turnYielded;
    private bool _turnCancelled;
    private bool _isAutonomousTurnActive;
    private bool _assistantOutputTruncated;
    private bool _thinkingOutputTruncated;
    private long _turnCounter;
    private long _autonomousTurnCounter;
    private long _permissionCounter;
    private int _closed;
    private int _disposed;

    private bool _inLineProcessing;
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
    public bool IsQuiet =>
        _activePromptTask is null
        && !(_isAutonomousTurnActive && SupportsAutonomousTurnBoundaries)
        && _pendingPrompts.Count == 0
        && !HasActiveBackgroundWork;

    /// <summary>Gets a value indicating whether provider-tracked background work is currently active.</summary>
    protected virtual bool HasActiveBackgroundWork => false;

    /// <summary>
    /// Gets a value indicating whether unsolicited turn-content updates open and track autonomous turn boundaries
    /// when no user prompt is active.
    /// </summary>
    protected virtual bool SupportsAutonomousTurnBoundaries => false;

    /// <summary>Gets a value indicating whether a caller-initiated prompt request is currently in flight.</summary>
    protected bool HasActiveUserPrompt => _activePromptTask is not null;

    /// <summary>Gets a value indicating whether an autonomous turn is currently active.</summary>
    protected bool HasActiveAutonomousTurn => _isAutonomousTurnActive;

    /// <summary>Gets a value indicating whether the session-open handshake has completed.</summary>
    protected bool HasOpenedSession => _hasOpenedSession;

    /// <summary>Gets the identifier of the currently active user or autonomous turn, if any.</summary>
    protected string? ActiveTurnId => _activeTurnId;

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

        int pendingBefore = _rpc.PendingRequestCount;
        _lazyNotificationEvents.Reset();
        _inLineProcessing = true;
        _activeSourceLine = lineNumber;
        _activeReadAtUtc = readAtUtc;
        try
        {
            await _rpc.ProcessInboundLineAsync(line, ct).ConfigureAwait(false);
        }
        finally
        {
            _inLineProcessing = false;
        }

        List<AgentEvent>? events = _lazyNotificationEvents.Detach();
        bool completedPendingRequest = _rpc.PendingRequestCount < pendingBefore;

        if (_phase == ConnectionPhase.Initializing && _initializeTask is { } initTask && (initTask.IsCompleted || completedPendingRequest))
        {
            events ??= [];
            await HandleInitializeCompletedAsync(initTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_phase == ConnectionPhase.OpeningSession && _sessionOpenTask is { } openTask && (openTask.IsCompleted || completedPendingRequest))
        {
            events ??= [];
            await HandleSessionOpenCompletedAsync(openTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_phase == ConnectionPhase.LoadingForkedSession && _sessionOpenTask is { } loadTask && (loadTask.IsCompleted || completedPendingRequest))
        {
            events ??= [];
            await HandlePostForkSessionLoadCompletedAsync(loadTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_phase == ConnectionPhase.ConfiguringSession && _pendingConfigTasks.Count > 0 && completedPendingRequest)
        {
            events ??= [];
            await HandleSessionConfigureProgressAsync(lineNumber, readAtUtc, events).ConfigureAwait(false);
        }
        else if (_activePromptTask is { } promptTask && (promptTask.IsCompleted || completedPendingRequest))
        {
            events ??= [];
            await HandlePromptCompletedAsync(promptTask, lineNumber, readAtUtc, events).ConfigureAwait(false);
        }

        if (_phase == ConnectionPhase.Ready
            && _activePromptTask is null
            && !(_isAutonomousTurnActive && SupportsAutonomousTurnBoundaries)
            && _pendingPrompts.Count > 0)
        {
            FlushNextQueuedPrompt();
        }

        return events ?? (IReadOnlyList<AgentEvent>)[];
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo)
    {
        ArgumentNullException.ThrowIfNull(exitInfo);

        List<AgentEvent> events = [];
        DateTimeOffset now = _timeProvider.GetUtcNow();

        bool hadActiveUserTurn = _activePromptTask is not null && !string.IsNullOrEmpty(_activeTurnId);
        bool hadActiveAutonomousTurn = !hadActiveUserTurn && _isAutonomousTurnActive && !string.IsNullOrEmpty(_activeTurnId);
        bool hadActiveTurn = hadActiveUserTurn || hadActiveAutonomousTurn;
        TurnOrigin activeTurnOrigin = hadActiveAutonomousTurn ? TurnOrigin.Autonomous : TurnOrigin.User;
        string? turnId = _activeTurnId;
        string? promptKey = _activePromptKey;
        DateTimeOffset turnStartedAtUtc = _turnStartedAtUtc;
        bool wasCancelled = _turnCancelled;

        _phase = ConnectionPhase.Closed;
        _activePromptTask = null;
        _isAutonomousTurnActive = false;
        _pendingConfigTasks.Clear();
        _pendingPrompts.Clear();
        _toolNamesByCallId.Clear();
        OnConnectionClosed();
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
            EmitProcessExitTurnEvent(events, now, turnId, promptKey, turnStartedAtUtc, wasCancelled, exitInfo.Reason, activeTurnOrigin);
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
        ProcessExitReason reason,
        TurnOrigin origin)
    {
        EmitFinalizedTurnItems(events, _lastLineNumber, now);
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
            Model = !string.IsNullOrWhiteSpace(_spec.Model) ? _spec.Model : null,
            Origin = origin,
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

        if (_phase != ConnectionPhase.Ready
            || _activePromptTask is not null
            || (_isAutonomousTurnActive && SupportsAutonomousTurnBoundaries))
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
                _vendorSessionId,
                static (writer, sessionId) => AcpProtocolCodec.WriteSessionIdObject(writer, sessionId),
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
                    _vendorSessionId,
                    static (writer, sessionId) => AcpProtocolCodec.WriteSessionIdObject(writer, sessionId),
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
        OnConnectionClosed();
        DisposeHandshakeTimeout();
        _rpc.Dispose();
        _connectionCts.Dispose();
    }

    /// <summary>
    /// Invoked when the connection closes, exits, or is disposed so subclasses can release tracked state.
    /// </summary>
    protected virtual void OnConnectionClosed()
    {
    }

    /// <summary>
    /// Finalizes the active (or implicitly opened) autonomous turn and emits its terminal <see cref="TurnEvent"/>.
    /// </summary>
    /// <param name="lineNumber">The 1-based stdout line number.</param>
    /// <param name="readAtUtc">UTC timestamp when the line was read.</param>
    /// <param name="events">Output event collection.</param>
    /// <param name="stopReason">Optional provider stop reason.</param>
    /// <param name="usageContainer">Optional JSON element carrying usage or turn metrics.</param>
    /// <param name="elapsedMs">Optional provider-reported elapsed duration in milliseconds.</param>
    /// <param name="errorMessage">Optional error message reported for the autonomous turn.</param>
    /// <param name="errorKind">Optional error kind or code reported for the autonomous turn.</param>
    protected void CompleteAutonomousTurn(
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events,
        string? stopReason = null,
        JsonElement usageContainer = default,
        long? elapsedMs = null,
        string? errorMessage = null,
        string? errorKind = null)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (_activePromptTask is not null)
        {
            return;
        }

        string turnId = _isAutonomousTurnActive && !string.IsNullOrEmpty(_activeTurnId)
            ? _activeTurnId
            : EnsureAutonomousTurnStarted(lineNumber, readAtUtc, events);
        long durationMs = elapsedMs is >= 0 ? elapsedMs.Value : ComputeDurationMs(_turnStartedAtUtc, readAtUtc);
        bool wasYielded = _turnYielded;
        bool wasCancelled = _turnCancelled;

        EmitFinalizedTurnItems(events, lineNumber, readAtUtc);

        (int? numTurns, long? durationApiMs) = ExtractAutonomousUsage(usageContainer, turnId, lineNumber, readAtUtc, events);
        TurnOutcome outcome = MapAutonomousStopOutcome(stopReason, wasYielded, wasCancelled, errorMessage, errorKind);
        string resolvedStopReason = ResolveAutonomousStopReason(stopReason, errorKind, outcome, wasYielded, wasCancelled);
        IReadOnlyList<string> errors = string.IsNullOrWhiteSpace(errorMessage) ? [] : [errorMessage];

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
            PromptKey = null,
            Outcome = outcome,
            StopReason = resolvedStopReason,
            DurationMs = durationMs,
            Errors = errors,
            Model = !string.IsNullOrWhiteSpace(_spec.Model) ? _spec.Model : null,
            NumTurns = numTurns,
            DurationApiMs = durationApiMs,
            Origin = TurnOrigin.Autonomous,
        });

        ClearTurnState();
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
        result.ValueKind == JsonValueKind.Object ? AcpProtocolCodec.GetString(result, "sessionId"u8) : null;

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
            ? AcpProtocolCodec.GetString(toolCall, "name"u8)
                ?? AcpProtocolCodec.GetString(toolCall, "title"u8)
                ?? AcpProtocolCodec.GetString(toolCall, "toolName"u8)
                ?? AcpProtocolCodec.GetString(toolCall, "kind"u8)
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

        ReadOnlySpan<char> span = rawToolName.AsSpan();
        if (span.StartsWith("mcp", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        if (span.ContainsAny(s_fileReadTerms))
        {
            return CanonicalToolKind.FileRead;
        }

        if (span.ContainsAny(s_fileSearchTerms))
        {
            return span.Contains("web", StringComparison.OrdinalIgnoreCase)
                ? CanonicalToolKind.WebSearch
                : CanonicalToolKind.FileSearch;
        }

        if (span.ContainsAny(s_fileWriteTerms))
        {
            return CanonicalToolKind.FileWrite;
        }

        if (span.ContainsAny(s_shellExecTerms))
        {
            return CanonicalToolKind.ShellExec;
        }

        if (span.Contains("fetch", StringComparison.OrdinalIgnoreCase))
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
        (AgentCapabilities negotiated, bool supportsSessionClose) =
            AcpProtocolCodec.NegotiateCapabilities(initializeResult, _staticCapabilities, _supportsSessionClose);
        _supportsSessionClose = supportsSessionClose;
        return negotiated;
    }

    /// <summary>
    /// Resolves the JSON object carrying token usage metrics from an ACP notification or RPC result container.
    /// </summary>
    /// <remarks>
    /// Defaults to inspecting <c>usage</c>, <c>_meta.turnUsage</c>, and <c>_meta.usage</c>, falling back to
    /// <paramref name="container"/>. Override to inspect provider-specific nested usage paths such as
    /// <c>_meta.antigravity.turnUsage</c>.
    /// </remarks>
    /// <param name="container">The JSON object containing usage fields or nested metadata.</param>
    /// <returns>The resolved usage JSON element.</returns>
    protected virtual JsonElement ResolveUsageElement(JsonElement container)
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
        Task<JsonElement> initTask = _rpc.SendRequestAsync("initialize", AcpProtocolCodec.WriteInitializeParams, initToken);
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
        string inputJson = AcpProtocolCodec.ExtractPermissionInputJson(parameters);
        JsonElement toolCall = parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("toolCall"u8, out JsonElement tc)
            && tc.ValueKind == JsonValueKind.Object
            ? tc
            : default;
        CanonicalToolKind canonicalKind = ClassifyPermissionToolCall(toolCall, rawToolName);

        if (_spec.DisableBuiltInTools
            && canonicalKind is not (CanonicalToolKind.McpTool or CanonicalToolKind.ToolDiscovery or CanonicalToolKind.SkillInvoke))
        {
            string rejectOptionId = AcpProtocolCodec.SelectPermissionOptionId(parameters, "reject_once");
            return AcpProtocolCodec.BuildPermissionOutcomePayload(rejectOptionId);
        }

        ToolPermissionDecision decision = await _permissionCallback
            .EvaluateAsync(new ToolPermissionRequest(requestId, rawToolName, canonicalKind, inputJson), ct)
            .ConfigureAwait(false);

        string preferredKind = decision.Allowed ? "allow_once" : "reject_once";
        string optionId = AcpProtocolCodec.SelectPermissionOptionId(parameters, preferredKind);
        return AcpProtocolCodec.BuildPermissionOutcomePayload(optionId);
    }

    internal ValueTask HandleNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (!_inLineProcessing)
        {
            return ValueTask.CompletedTask;
        }

        bool isForeignSession = IsForeignSession(parameters);
        if (string.Equals(method, "session/update", StringComparison.Ordinal))
        {
            if (isForeignSession)
            {
                return ValueTask.CompletedTask;
            }

            HandleSessionUpdate(parameters, _activeSourceLine, _activeReadAtUtc, _lazyNotificationEvents);
        }

        if (!isForeignSession && !HasUsageEvent(_lazyNotificationEvents))
        {
            string turnId = _activeTurnId ?? "turn-0";
            if (TryExtractNotificationMetaUsage(parameters, turnId, _activeSourceLine, _activeReadAtUtc, _lazyNotificationEvents.Count, out UsageObservedEvent? usage))
            {
                _lazyNotificationEvents.Add(usage!);
            }
        }

        TryExtractProviderEvents(method, parameters, _activeSourceLine, _activeReadAtUtc, _lazyNotificationEvents);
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
        _agentVersion = AcpProtocolCodec.ExtractAgentVersion(result);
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
                (this, _vendorSessionId),
                static (writer, state) => state.Item1.WriteSessionOpenParams(writer, state._vendorSessionId, includeMeta: false),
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
                (_vendorSessionId, configId, value),
                static (writer, state) => AcpProtocolCodec.WriteSetConfigOptionParams(writer, state._vendorSessionId, state.configId, state.value),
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

        EmitFinalizedTurnItems(events, lineNumber, readAtUtc);

        PromptCompletionResult completion = await ResolvePromptCompletionAsync(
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
            Outcome = completion.Outcome,
            StopReason = completion.StopReason,
            DurationMs = durationMs,
            Errors = completion.Errors,
            Model = !string.IsNullOrWhiteSpace(_spec.Model) ? _spec.Model : null,
            NumTurns = completion.NumTurns,
            DurationApiMs = completion.DurationApiMs,
        });

        ClearTurnState();
        FlushNextQueuedPrompt();
    }

    private async ValueTask<PromptCompletionResult> ResolvePromptCompletionAsync(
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
            return new PromptCompletionResult(TurnOutcome.Interrupted, "cancelled", [], null, null);
        }
        catch (JsonRpcException rpcEx)
        {
            return wasCancelled
                ? new PromptCompletionResult(TurnOutcome.Interrupted, "cancelled", [], null, null)
                : new PromptCompletionResult(
                    AcpProtocolCodec.IsQuotaError(rpcEx.Error) ? TurnOutcome.QuotaLimit : TurnOutcome.Error,
                    rpcEx.Error.Message,
                    string.IsNullOrWhiteSpace(rpcEx.Error.Message) ? [] : [rpcEx.Error.Message],
                    null,
                    null);
        }
        catch (Exception ex)
        {
            return wasCancelled
                ? new PromptCompletionResult(TurnOutcome.Interrupted, "cancelled", [], null, null)
                : new PromptCompletionResult(TurnOutcome.Error, ex.Message, [], null, null);
        }

        string? stopReason = result.ValueKind == JsonValueKind.Object ? AcpProtocolCodec.GetString(result, "stopReason"u8) : null;
        if (!HasUsageEvent(events)
            && TryExtractUsage(result, turnId, isTurnTotal: true, lineNumber, readAtUtc, events.Count, out UsageObservedEvent? usage))
        {
            events.Add(usage!);
        }

        (int? numTurns, long? durationApiMs) = ExtractTurnMetrics(result);
        TurnOutcome outcome = MapPromptStopOutcome(stopReason, wasYielded, wasCancelled);
        string resolvedStopReason = stopReason ?? (wasYielded ? "yield" : wasCancelled ? "cancelled" : "end_turn");
        return new PromptCompletionResult(outcome, resolvedStopReason, [], numTurns, durationApiMs);
    }

    private (int? NumTurns, long? DurationApiMs) ExtractTurnMetrics(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        JsonElement usage = ResolveUsageElement(result);
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        return (
            AcpProtocolCodec.GetOptionalInt32(usage, "numTurns"u8),
            AcpProtocolCodec.GetOptionalInt64(usage, "apiDurationMs"u8));
    }

    private static TurnOutcome MapPromptStopOutcome(string? stopReason, bool wasYielded, bool wasCancelled)
    {
        if (wasYielded)
        {
            return TurnOutcome.Yielded;
        }

        if (wasCancelled || string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.Interrupted;
        }

        if (string.Equals(stopReason, "refusal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stopReason, "content_filter", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.Refusal;
        }

        if (string.Equals(stopReason, "max_tokens", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stopReason, "max_turn_requests", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.MaxTurns;
        }

        return TurnOutcome.Success;
    }

    private (int? NumTurns, long? DurationApiMs) ExtractAutonomousUsage(
        JsonElement usageContainer,
        string turnId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        if (usageContainer.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        if (!HasUsageEvent(events)
            && TryExtractUsage(usageContainer, turnId, isTurnTotal: true, lineNumber, readAtUtc, events.Count, out UsageObservedEvent? usage))
        {
            events.Add(usage!);
        }

        return ExtractTurnMetrics(usageContainer);
    }

    private static TurnOutcome MapAutonomousStopOutcome(
        string? stopReason,
        bool wasYielded,
        bool wasCancelled,
        string? errorMessage,
        string? errorKind)
    {
        if (wasYielded)
        {
            return TurnOutcome.Yielded;
        }

        if (wasCancelled
            || string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stopReason, "interrupted", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.Interrupted;
        }

        if (IsQuotaErrorText(errorKind)
            || IsQuotaErrorText(errorMessage)
            || string.Equals(stopReason, "quota_limit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stopReason, "rate_limit", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.QuotaLimit;
        }

        if (!string.IsNullOrWhiteSpace(errorMessage)
            || !string.IsNullOrWhiteSpace(errorKind)
            || string.Equals(stopReason, "error", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.Error;
        }

        return MapPromptStopOutcome(stopReason, wasYielded: false, wasCancelled: false);
    }

    private static string ResolveAutonomousStopReason(
        string? stopReason,
        string? errorKind,
        TurnOutcome outcome,
        bool wasYielded,
        bool wasCancelled)
    {
        if (!string.IsNullOrWhiteSpace(stopReason))
        {
            return stopReason;
        }

        if (!string.IsNullOrWhiteSpace(errorKind))
        {
            return errorKind;
        }

        if (wasYielded)
        {
            return "yield";
        }

        if (wasCancelled)
        {
            return "cancelled";
        }

        return outcome == TurnOutcome.Error ? "error" : "end_turn";
    }

    private static bool IsQuotaErrorText(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (text.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || text.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("429", StringComparison.Ordinal)
            || text.Contains("resource exhausted", StringComparison.OrdinalIgnoreCase)
            || text.Contains("resource_exhausted", StringComparison.OrdinalIgnoreCase));

    private bool IsForeignSession(JsonElement parameters) =>
        _hasOpenedSession
        && !string.IsNullOrWhiteSpace(_vendorSessionId)
        && parameters.ValueKind == JsonValueKind.Object
        && AcpProtocolCodec.GetString(parameters, "sessionId"u8) is { Length: > 0 } frameSessionId
        && !string.Equals(frameSessionId, _vendorSessionId, StringComparison.Ordinal);

    private string EnsureAutonomousTurnStarted(ulong lineNumber, DateTimeOffset readAtUtc, IList<AgentEvent> events)
    {
        if (_activePromptTask is not null
            || _isAutonomousTurnActive
            || _phase != ConnectionPhase.Ready
            || !SupportsAutonomousTurnBoundaries)
        {
            return _activeTurnId ?? "turn-0";
        }

        long seq = Interlocked.Increment(ref _autonomousTurnCounter);
        string turnId = string.Create(CultureInfo.InvariantCulture, $"auto-turn-{seq}");
        _isAutonomousTurnActive = true;
        _activeTurnId = turnId;
        _activeAssistantItemId = string.Concat(turnId, ":assistant");
        _activeThinkingItemId = string.Concat(turnId, ":thinking");
        _activePromptKey = null;
        _turnStartedAtUtc = readAtUtc;
        _assistantTextBuilder.Clear();
        _thinkingTextBuilder.Clear();
        _assistantByteOffset = 0;
        _thinkingByteOffset = 0;
        _turnYielded = false;
        _turnCancelled = false;
        _assistantOutputTruncated = false;
        _thinkingOutputTruncated = false;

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
            IsCompleted = false,
            PromptKey = null,
            Origin = TurnOrigin.Autonomous,
        });

        return turnId;
    }

    private void HandleSessionUpdate(
        JsonElement parameters,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || IsForeignSession(parameters)
            || !parameters.TryGetProperty("update"u8, out JsonElement update)
            || update.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!update.TryGetProperty("sessionUpdate"u8, out JsonElement updateTypeElement)
            || updateTypeElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        if (updateTypeElement.ValueEquals("agent_message_chunk"u8))
        {
            EnsureAutonomousTurnStarted(lineNumber, readAtUtc, events);
            EmitMessageChunk(update, lineNumber, readAtUtc, events);
        }
        else if (updateTypeElement.ValueEquals("agent_thought_chunk"u8))
        {
            EnsureAutonomousTurnStarted(lineNumber, readAtUtc, events);
            EmitThoughtChunk(update, lineNumber, readAtUtc, events);
        }
        else if (updateTypeElement.ValueEquals("tool_call"u8))
        {
            EnsureAutonomousTurnStarted(lineNumber, readAtUtc, events);
            EmitToolCall(update, lineNumber, readAtUtc, events);
        }
        else if (updateTypeElement.ValueEquals("tool_call_update"u8))
        {
            EnsureAutonomousTurnStarted(lineNumber, readAtUtc, events);
            EmitToolCallUpdate(update, lineNumber, readAtUtc, events);
        }
        else if (updateTypeElement.ValueEquals("usage_update"u8))
        {
            string turnId = EnsureAutonomousTurnStarted(lineNumber, readAtUtc, events);
            if (TryExtractUsage(update, turnId, isTurnTotal: false, lineNumber, readAtUtc, events.Count, out UsageObservedEvent? usage))
            {
                events.Add(usage!);
            }
        }
    }

    private void EmitMessageChunk(JsonElement update, ulong lineNumber, DateTimeOffset readAtUtc, IList<AgentEvent> events)
    {
        string? text = AcpProtocolCodec.ExtractChunkText(update);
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
            ItemId = _activeAssistantItemId,
            ByteOffset = _assistantByteOffset,
            DeltaText = accepted,
            Kind = ContentDeltaKind.Text,
        });
        _assistantByteOffset += (ulong)Encoding.UTF8.GetByteCount(accepted);
    }

    private void EmitThoughtChunk(JsonElement update, ulong lineNumber, DateTimeOffset readAtUtc, IList<AgentEvent> events)
    {
        string? text = AcpProtocolCodec.ExtractChunkText(update);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        string accepted = AppendBounded(_thinkingTextBuilder, text, ref _thinkingOutputTruncated, "thinking", lineNumber, readAtUtc, events);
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
            ItemId = _activeThinkingItemId,
            ByteOffset = _thinkingByteOffset,
            DeltaText = accepted,
            Kind = ContentDeltaKind.Thinking,
        });
        _thinkingByteOffset += (ulong)Encoding.UTF8.GetByteCount(accepted);
    }

    private string AppendBounded(
        StringBuilder builder,
        string text,
        ref bool truncated,
        string streamName,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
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
        IList<AgentEvent> events,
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

    private void EmitToolCall(JsonElement update, ulong lineNumber, DateTimeOffset readAtUtc, IList<AgentEvent> events)
    {
        string toolCallId = AcpProtocolCodec.GetString(update, "toolCallId"u8) ?? AcpProtocolCodec.GetString(update, "id"u8) ?? "unknown";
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

    private void EmitToolCallUpdate(JsonElement update, ulong lineNumber, DateTimeOffset readAtUtc, IList<AgentEvent> events)
    {
        string? status = AcpProtocolCodec.GetString(update, "status"u8);
        bool isCompleted = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
        bool isFailed = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);
        bool isCancelled = string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);
        if (!isCompleted && !isFailed && !isCancelled)
        {
            return;
        }

        string toolCallId = AcpProtocolCodec.GetString(update, "toolCallId"u8) ?? AcpProtocolCodec.GetString(update, "id"u8) ?? "unknown";
        string? toolName = AcpProtocolCodec.GetString(update, "name"u8)
            ?? AcpProtocolCodec.GetString(update, "title"u8)
            ?? _toolNamesByCallId.GetValueOrDefault(toolCallId);
        _toolNamesByCallId.Remove(toolCallId);
        string? outputText = AcpProtocolCodec.ExtractToolOutputText(update);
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
        AcpProtocolCodec.WriteSortedMcpServers(writer, _spec.McpServers);

        if (includeMeta)
        {
            WriteSessionOpenMeta(writer, _spec);
        }

        writer.WriteEndObject();
    }

    private void FlushNextQueuedPrompt()
    {
        if (_phase != ConnectionPhase.Ready
            || _activePromptTask is not null
            || (_isAutonomousTurnActive && SupportsAutonomousTurnBoundaries)
            || _pendingPrompts.Count == 0)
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

        _isAutonomousTurnActive = false;
        _activeTurnId = turnId;
        _activeAssistantItemId = string.Concat(turnId, ":assistant");
        _activeThinkingItemId = string.Concat(turnId, ":thinking");
        _activePromptKey = sendKey;
        _turnStartedAtUtc = _timeProvider.GetUtcNow();
        _assistantTextBuilder.Clear();
        _thinkingTextBuilder.Clear();
        _assistantByteOffset = 0;
        _thinkingByteOffset = 0;
        _turnYielded = false;
        _turnCancelled = false;
        _assistantOutputTruncated = false;
        _thinkingOutputTruncated = false;

        Task<JsonElement> promptTask = _rpc.SendRequestAsync(
            "session/prompt",
            (_vendorSessionId, prompt),
            static (writer, state) => AcpProtocolCodec.WritePromptParams(writer, state._vendorSessionId, state.prompt),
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

    private void EmitFinalizedTurnItems(IList<AgentEvent> events, ulong lineNumber, DateTimeOffset readAtUtc)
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
                ItemId = _activeThinkingItemId,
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
                ItemId = _activeAssistantItemId,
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
        string code = exception is JsonRpcException rpcEx && rpcEx.Error.Code == AcpProtocolCodec.AuthOrQuotaErrorCode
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
        _isAutonomousTurnActive = false;
        _activeTurnId = null;
        _activeAssistantItemId = DefaultAssistantItemId;
        _activeThinkingItemId = DefaultThinkingItemId;
        _activePromptKey = null;
        _assistantTextBuilder.Clear();
        _thinkingTextBuilder.Clear();
        _toolNamesByCallId.Clear();
        _assistantByteOffset = 0;
        _thinkingByteOffset = 0;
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

    private bool TryExtractNotificationMetaUsage(
        JsonElement parameters,
        string turnId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex,
        out UsageObservedEvent? usageEvent)
    {
        usageEvent = null;
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (parameters.TryGetProperty("_meta"u8, out _)
            && TryExtractNestedUsage(parameters, turnId, lineNumber, readAtUtc, eventIndex, out usageEvent))
        {
            return true;
        }

        if (parameters.TryGetProperty("update"u8, out JsonElement update)
            && update.ValueKind == JsonValueKind.Object
            && update.TryGetProperty("_meta"u8, out _)
            && TryExtractNestedUsage(update, turnId, lineNumber, readAtUtc, eventIndex, out usageEvent))
        {
            return true;
        }

        return false;
    }

    private bool TryExtractNestedUsage(
        JsonElement container,
        string turnId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex,
        out UsageObservedEvent? usageEvent)
    {
        JsonElement resolved = ResolveUsageElement(container);
        if (resolved.ValueKind != JsonValueKind.Object
            || resolved.TryGetProperty("sessionUpdate"u8, out _)
            || resolved.TryGetProperty("update"u8, out _))
        {
            usageEvent = null;
            return false;
        }

        return TryBuildUsageEvent(resolved, turnId, isTurnTotal: true, lineNumber, readAtUtc, eventIndex, out usageEvent);
    }

    // Maps cacheWrite5mTokens/cacheWriteTokens/cachedWriteTokens/cacheCreationTokens/cache_creation_input_tokens/cache_write_input_tokens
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
        return TryBuildUsageEvent(usage, turnId, isTurnTotal, lineNumber, readAtUtc, eventIndex, out usageEvent);
    }

    private bool TryBuildUsageEvent(
        JsonElement usage,
        string defaultTurnId,
        bool isTurnTotal,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex,
        out UsageObservedEvent? usageEvent)
    {
        usageEvent = null;
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        UsageMetrics metrics = ExtractUsageMetrics(usage);
        if (!metrics.HasData)
        {
            return false;
        }

        string turnId = AcpProtocolCodec.GetString(usage, "turnId"u8)
            ?? AcpProtocolCodec.GetString(usage, "turn_id"u8)
            ?? defaultTurnId;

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
            Model = AcpProtocolCodec.GetString(usage, "model"u8) ?? _spec.Model ?? "unknown",
            InputTokens = metrics.InputTokens,
            OutputTokens = metrics.OutputTokens,
            CacheReadTokens = metrics.CacheReadTokens,
            CacheWrite5mTokens = metrics.CacheWrite5mTokens,
            CacheWrite1hTokens = metrics.CacheWrite1hTokens,
            ContextWindowTokens = metrics.ContextWindowTokens,
            EstimatedCostUsd = metrics.EstimatedCostUsd,
            IsTurnTotal = isTurnTotal,
        };
        return true;
    }

    private static UsageMetrics ExtractUsageMetrics(JsonElement usage)
    {
        ulong inputTokens = AcpProtocolCodec.GetOptionalUInt64(usage, "inputTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "input_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "promptTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "prompt_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "used"u8)
            ?? 0;
        // Note: thoughtTokens/reasoningTokens are subsets of outputTokens on agy 1.6.3 and grok 1.0.116; do not double-count.
        ulong outputTokens = AcpProtocolCodec.GetOptionalUInt64(usage, "outputTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "output_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "completionTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "completion_tokens"u8)
            ?? 0;
        ulong cacheReadTokens = AcpProtocolCodec.GetOptionalUInt64(usage, "cacheReadTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cachedReadTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cache_read_input_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cachedInputTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cached_input_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cachedTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cached_tokens"u8)
            ?? 0;
        ulong cacheWrite5m = AcpProtocolCodec.GetOptionalUInt64(usage, "cacheWrite5mTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cacheWriteTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cachedWriteTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cacheCreationTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cache_creation_input_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cache_write_input_tokens"u8)
            ?? 0;
        ulong cacheWrite1h = AcpProtocolCodec.GetOptionalUInt64(usage, "cacheWrite1hTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "cache_write_1h_tokens"u8)
            ?? 0;
        ulong contextWindow = AcpProtocolCodec.GetOptionalUInt64(usage, "contextWindowTokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "context_window_tokens"u8)
            ?? AcpProtocolCodec.GetOptionalUInt64(usage, "size"u8)
            ?? 0;
        decimal? costUsd = AcpProtocolCodec.ExtractCostUsd(usage);

        return new UsageMetrics(
            inputTokens,
            outputTokens,
            cacheReadTokens,
            cacheWrite5m,
            cacheWrite1h,
            contextWindow,
            costUsd);
    }

    private readonly record struct UsageMetrics(
        ulong InputTokens,
        ulong OutputTokens,
        ulong CacheReadTokens,
        ulong CacheWrite5mTokens,
        ulong CacheWrite1hTokens,
        ulong ContextWindowTokens,
        decimal? EstimatedCostUsd)
    {
        public bool HasData =>
            InputTokens != 0
            || OutputTokens != 0
            || CacheReadTokens != 0
            || CacheWrite5mTokens != 0
            || CacheWrite1hTokens != 0
            || ContextWindowTokens != 0
            || EstimatedCostUsd.HasValue;
    }

    private string ExtractPermissionRequestId(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            if (parameters.TryGetProperty("toolCall"u8, out JsonElement toolCall)
                && toolCall.ValueKind == JsonValueKind.Object)
            {
                string? toolCallId = AcpProtocolCodec.GetString(toolCall, "toolCallId"u8)
                    ?? AcpProtocolCodec.GetString(toolCall, "id"u8);
                if (!string.IsNullOrWhiteSpace(toolCallId))
                {
                    return toolCallId;
                }
            }

            string? reqId = AcpProtocolCodec.GetString(parameters, "requestId"u8);
            if (!string.IsNullOrWhiteSpace(reqId))
            {
                return reqId;
            }
        }

        long id = Interlocked.Increment(ref _permissionCounter);
        return AcpProtocolCodec.FormatPermissionId(id);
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

            return AcpProtocolCodec.GetString(parameters, "toolName"u8)
                ?? AcpProtocolCodec.GetString(parameters, "title"u8)
                ?? "unknown";
        }

        return "unknown";
    }

    private static bool HasUsageEvent(IList<AgentEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is UsageObservedEvent)
            {
                return true;
            }
        }

        return false;
    }

    private static long ComputeDurationMs(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        long ms = (long)(endUtc - startUtc).TotalMilliseconds;
        return ms < 0 ? 0 : ms;
    }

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

    private readonly record struct PromptCompletionResult(
        TurnOutcome Outcome,
        string? StopReason,
        IReadOnlyList<string> Errors,
        int? NumTurns,
        long? DurationApiMs);

    private sealed class LazyEventList : IList<AgentEvent>
    {
        private const int MaxRetainedCapacity = 64;
        private List<AgentEvent>? _inner;

        public void Reset()
        {
            if (_inner is null)
            {
                return;
            }

            if (_inner.Capacity > MaxRetainedCapacity)
            {
                _inner = null;
            }
            else
            {
                _inner.Clear();
            }
        }

        public List<AgentEvent>? Detach()
        {
            if (_inner is null || _inner.Count == 0)
            {
                return null;
            }

            List<AgentEvent> result = _inner;
            _inner = null;
            return result;
        }

        public AgentEvent this[int index]
        {
            get => _inner is not null ? _inner[index] : throw new ArgumentOutOfRangeException(nameof(index));
            set => (_inner ?? throw new ArgumentOutOfRangeException(nameof(index)))[index] = value;
        }

        public int Count => _inner?.Count ?? 0;

        public bool IsReadOnly => false;

        public void Add(AgentEvent item) => (_inner ??= []).Add(item);

        public void Clear() => _inner?.Clear();

        public bool Contains(AgentEvent item) => _inner?.Contains(item) ?? false;

        public void CopyTo(AgentEvent[] array, int arrayIndex) => _inner?.CopyTo(array, arrayIndex);

        public IEnumerator<AgentEvent> GetEnumerator() => (_inner ?? []).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public int IndexOf(AgentEvent item) => _inner?.IndexOf(item) ?? -1;

        public void Insert(int index, AgentEvent item) => (_inner ??= []).Insert(index, item);

        public bool Remove(AgentEvent item) => _inner?.Remove(item) ?? false;

        public void RemoveAt(int index) => (_inner ?? throw new ArgumentOutOfRangeException(nameof(index))).RemoveAt(index);
    }
}
