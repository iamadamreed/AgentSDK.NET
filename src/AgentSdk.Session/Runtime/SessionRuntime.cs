using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Pricing;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Session.Storage;

namespace AgentSdk.Session.Runtime;

/// <summary>
/// Single-writer bounded-channel actor managing warm multi-turn execution, idle sleep,
/// yield-and-hibernate, lock-free snapshot reads, zero-wake forks, idempotency, budgets,
/// quota parking, and <c>gen_ai.*</c> observability for one agent session.
/// </summary>
/// <remarks>
/// <para>
/// <b>Single-writer serialization:</b> all mutable session state, process lifecycle transitions,
/// inbound harness lines, and idle timers execute sequentially on a single bounded-channel reader
/// loop (<c>SingleReader = true</c>). External callers read <see cref="CurrentSnapshot"/> lock-free
/// via <c>Volatile.Read</c> (allowing forks without waking parked parents).
/// </para>
/// <para>
/// <b>Yield-and-Hibernate (0 MB parked RAM):</b> on <see cref="TurnOutcome.Yielded"/>,
/// <see cref="TurnOutcome.QuotaLimit"/>, or idle timeout, the child harness process and pipes are
/// torn down while preserving <see cref="SessionSnapshot.VendorSessionId"/> and pending interactions
/// durably; the next prompt or interaction resolution wakes the session via <see cref="StartMode.Resume"/>.
/// </para>
/// <para>
/// <b>Prompt-cache preservation:</b> resuming or forking a session with prior completed turns sets
/// a one-shot check that emits a <c>cache.miss_on_resume</c> warning <see cref="NoticeEvent"/> if the
/// provider reports <c>CacheReadRatio == 0</c>.
/// </para>
/// </remarks>
public sealed class SessionRuntime : IAgentSession
{
    private const int CommandChannelCapacity = 256;
    private const int DefaultMaxTurnOutputBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan FastCrashThreshold = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KillGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TerminateGracePeriod = TimeSpan.FromSeconds(2);

    private readonly SessionRuntimeOptions _options;
    private readonly Channel<SessionCommand> _controlCommands;
    private readonly Channel<InboundLineCommand> _inboundLines;
    private readonly Lock _cacheLock = new();
    private readonly Lock _permissionLock = new();
    private readonly Dictionary<string, TurnResult> _cachedTurnResults = new(StringComparer.Ordinal);
    private readonly Queue<string> _cachedTurnOrder = new();
    private readonly HashSet<string> _resolvedInteractionIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _resolvedInteractionOrder = new();
    private readonly Task _actorLoopTask;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TimeProvider _timeProvider;
    private readonly InMemorySessionStore? _inMemoryStore;
    private readonly TrackingPermissionPolicy _permissionCallback;

    private CancellationTokenSource _permissionEvalCts = new();
    private SessionSnapshot _currentSnapshot;
    private IProcessHandle? _processHandle;
    private IHarnessConnection? _connection;
    private CancellationTokenSource? _processPumpCts;
    private Task? _linePumpTask;
    private Task? _exitWatchTask;
    private Task<bool>? _pendingControlWait;
    private Task<bool>? _pendingInboundWait;
    private long _nextInFlightInboundId;
    private long _inFlightInboundId;
    private bool _controlCompleted;
    private bool _inboundCompleted;
    private ITimer? _idleTimer;
    private ITimer? _stallTimer;
    private ITimer? _turnTimeoutTimer;
    private ITimer? _processUptimeTimer;
    private ITimer? _sessionLifetimeTimer;
    private bool _sessionLifetimeDeferred;
    private bool _stallCheckDeferred;
    private bool _turnTimeoutDeferred;
    private CircuitLease? _sessionCircuitLease;
    private CircuitLease? _providerCircuitLease;
    private AccountId? _activeAccountId;
    private AccountLease? _activeAccountLease;
    private AccountAuthMaterial? _launchedAccountAuth;
    private string? _launchedConfigDirectory;
    private bool _allowAccountSwitchForNextLaunch;
    private int _admissionSlotHeld;
    private DateTimeOffset? _processStartedAtUtc;
    private bool _handshakeCompleted;
    private bool _recycleProcessAfterTurn;
    private TurnOutcome? _lastTurnOutcome;
    private decimal? _lastCumulativeProcessCostUsd;
    private int _activePermissionCallbacks;
    private long _permissionStartedAtUtcTicks;
    private ActiveTurnState? _activeTurn;
    private StartMode? _pendingStartMode;
    private string? _sourceVendorSessionId;
    private bool _hasPriorHistoryForNextTurn;
    private ulong _agentEpoch;
    private ulong _lastProcessedSourceLine;
    private ulong _eventCounter;
    private int _disposed;
    private bool _closed;

    /// <summary>
    /// Initializes a new instance of <see cref="SessionRuntime"/> and starts its single-writer actor loop.
    /// </summary>
    /// <param name="options">The session runtime configuration.</param>
    public SessionRuntime(SessionRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _timeProvider = options.TimeProvider;
        _currentSnapshot = NormalizeInitialSnapshot(options.InitialSnapshot, options.WorkerEpoch);
        _eventCounter = _currentSnapshot.LastSequence;
        _activeAccountId = options.AccountId ?? _currentSnapshot.AccountId;
        _agentEpoch = _currentSnapshot.AgentEpoch;
        _lastProcessedSourceLine = _currentSnapshot.LastProcessedSourceLine;
        _lastCumulativeProcessCostUsd = _currentSnapshot.LastCumulativeProcessCostUsd;
        _inMemoryStore = options.Journal as InMemorySessionStore;
        _permissionCallback = new TrackingPermissionPolicy(this, options.PermissionPolicy);
        _pendingStartMode = options.InitialStartMode == StartMode.Unspecified ? StartMode.New : options.InitialStartMode;
        _sourceVendorSessionId = options.SourceVendorSessionId;
        _hasPriorHistoryForNextTurn = options.InitialStartMode is StartMode.Resume or StartMode.Fork
            && (options.SourceCompletedTurns > 0 || options.InitialSnapshot.CompletedTurns > 0);

        BoundedChannelOptions channelOptions = new(CommandChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        };
        _controlCommands = Channel.CreateBounded<SessionCommand>(channelOptions);
        _inboundLines = Channel.CreateBounded<InboundLineCommand>(channelOptions);

        ArmSessionLifetimeTimer();
        _actorLoopTask = Task.Run(RunActorLoopAsync);
    }

    /// <inheritdoc />
    public SessionId Id => CurrentSnapshot.SessionId;

    /// <inheritdoc />
    public AgentProviderId Provider => _options.Driver.ProviderId;

    /// <inheritdoc />
    public AgentCapabilities Capabilities => _connection?.NegotiatedCapabilities ?? _options.Driver.StaticCapabilities;

    /// <inheritdoc />
    public SessionSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    /// <inheritdoc />
    public async Task<TurnResult> SendAsync(
        PromptInput prompt,
        SendOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ThrowIfDisposed();

        SendOptions resolvedOptions = options ?? new SendOptions();
        TaskCompletionSource<TurnResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(
            new SendCommand(prompt, resolvedOptions, tcs, StreamSink: null, ct),
            ct).ConfigureAwait(false);

        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> StreamTurnAsync(
        PromptInput prompt,
        SendOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ThrowIfDisposed();

        SendOptions resolvedOptions = options ?? new SendOptions();
        Channel<AgentEvent> streamChannel = Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(CommandChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        TaskCompletionSource<TurnResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(
            new SendCommand(prompt, resolvedOptions, tcs, streamChannel.Writer, ct),
            ct).ConfigureAwait(false);

        await foreach (AgentEvent evt in streamChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return evt;
        }

        _ = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<AgentEvent> WatchEventsAsync(
        ulong afterSequence = 0,
        CancellationToken ct = default)
    {
        return _options.Journal.WatchAsync(Id, afterSequence, ct);
    }

    /// <inheritdoc />
    public async Task InterruptAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(new InterruptCommand(tcs), ct).ConfigureAwait(false);
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Registers a durable yield-and-hibernate interaction wait raised by an MCP gate or subagent join.
    /// </summary>
    /// <param name="kind">Interaction kind (<c>"question"</c>, <c>"plan_approval"</c>, <c>"approval"</c>, or <c>"subagent_wait"</c>).</param>
    /// <param name="title">Human-readable prompt or title.</param>
    /// <param name="payloadJson">Optional structured JSON payload.</param>
    /// <param name="options">Optional selectable choices.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The assigned durable interaction identifier.</returns>
    public async Task<string> RegisterYieldInteractionAsync(
        string kind,
        string title,
        string? payloadJson = null,
        IReadOnlyList<InteractionOption>? options = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ThrowIfDisposed();

        TaskCompletionSource<string> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(
            new RegisterYieldCommand(kind, title, payloadJson, options ?? [], tcs),
            ct).ConfigureAwait(false);

        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ResolveInteractionAsync(
        InteractionResolution resolution,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        ThrowIfDisposed();

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(
            new ResolveInteractionCommand(resolution, tcs),
            ct).ConfigureAwait(false);

        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> ForkAsync(
        SessionForkOptions? options = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (!Capabilities.SupportsFork)
        {
            throw new CapabilityNotSupportedException(Provider, "fork");
        }

        // Lock-free snapshot read ensures zero wake of a parked parent session.
        SessionSnapshot parent = CurrentSnapshot;
        if (string.IsNullOrEmpty(parent.VendorSessionId))
        {
            throw new InvalidOperationException("Cannot fork a session before a vendor session has been established.");
        }

        SessionId childId = options?.ChildSessionId ?? new SessionId(string.Concat("sess-", Guid.NewGuid().ToString("N")));
        AccountId? stickyAccount = options?.AccountId ?? _activeAccountId ?? _options.AccountId ?? parent.AccountId;
        string childWorkingDir = options?.WorkingDirectory ?? _options.WorkingDirectory;
        string stateRoot = _options.SessionStateRootDirectory ?? Path.GetDirectoryName(_options.ConfigDirectory) ?? Path.GetTempPath();
        string childConfigDir = Path.Combine(stateRoot, childId.Value, "config");
        string childTempDir = Path.Combine(stateRoot, childId.Value, "tmp");

        _options.Driver.StageForkSessionFiles(_options.ConfigDirectory, childConfigDir, parent.VendorSessionId);

        SessionSnapshot childSnapshot = BuildForkChildSnapshot(parent, childId, stickyAccount);
        await _options.Registry.SaveAsync(childSnapshot, ct).ConfigureAwait(false);

        SessionRuntimeOptions childOptions = _options with
        {
            InitialSnapshot = childSnapshot,
            InitialStartMode = StartMode.Fork,
            SourceVendorSessionId = parent.VendorSessionId,
            SourceCompletedTurns = parent.CompletedTurns,
            AccountId = stickyAccount,
            WorkingDirectory = childWorkingDir,
            ConfigDirectory = childConfigDir,
            TempDirectory = childTempDir,
        };

        SessionRuntime child = new(childOptions);
        if (_options.OnForked is not null)
        {
            await _options.OnForked(child).ConfigureAwait(false);
        }

        return child;
    }

    private SessionSnapshot BuildForkChildSnapshot(
        SessionSnapshot parent,
        SessionId childId,
        AccountId? stickyAccount) => new()
        {
            SessionId = childId,
            Provider = parent.Provider,
            RunId = parent.RunId,
            AgentSlug = parent.AgentSlug,
            AccountId = stickyAccount,
            State = SessionState.AsleepIdle,
            JournalEpoch = parent.JournalEpoch,
            WorkerEpoch = parent.WorkerEpoch,
            ParentSessionId = parent.SessionId,
            Depth = parent.Depth + 1,
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
        };

    internal async Task<bool> TryReattachActiveProcessAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(new ReattachCommand(tcs, ct), ct).ConfigureAwait(false);
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SleepAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _controlCommands.Writer.WriteAsync(new SleepCommand("explicit", tcs), ct).ConfigureAwait(false);
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task CloseAsync(
        SessionCloseReason reason = SessionCloseReason.Completed,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_controlCommands.Writer.TryWrite(new CloseCommand(reason, tcs)))
        {
            await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await _controlCommands.Writer.WriteAsync(new CloseCommand(reason, tcs), ct).ConfigureAwait(false);
            await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        if (_options.OnClosed is not null)
        {
            await _options.OnClosed(Id).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_controlCommands.Writer.TryWrite(new CloseCommand(SessionCloseReason.Completed, tcs)))
            {
                await _disposeCts.CancelAsync().ConfigureAwait(false);
            }
            else
            {
                using CancellationTokenSource waitCts = new(TimeSpan.FromSeconds(5));
                await tcs.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _controlCommands.Writer.TryComplete();
            _inboundLines.Writer.TryComplete();
            DisposeAllTimers();

            try
            {
#pragma warning disable VSTHRD003
                await _actorLoopTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
            }

            if (_options.OnClosed is not null)
            {
                await _options.OnClosed(Id).ConfigureAwait(false);
            }

            lock (_permissionLock)
            {
                _permissionEvalCts.Dispose();
            }

            _disposeCts.Dispose();
        }
    }

    private async Task RunActorLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                if (_controlCommands.Reader.TryRead(out SessionCommand? controlCmd))
                {
                    await DispatchCommandAsync(controlCmd).ConfigureAwait(false);
                    continue;
                }

                if (_inFlightInboundId == 0 && _inboundLines.Reader.TryRead(out InboundLineCommand? lineCmd))
                {
                    await HandleInboundLineAsync(lineCmd).ConfigureAwait(false);
                    continue;
                }

                if (!await WaitForNextCommandAsync().ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            DisposeAllTimers();
            await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);
            FailActiveTurn(new OperationCanceledException("Session runtime was disposed."));
        }
    }

    private async Task<bool> WaitForNextCommandAsync()
    {
        if (!_controlCompleted && _pendingControlWait is null)
        {
            _pendingControlWait = _controlCommands.Reader.WaitToReadAsync(_disposeCts.Token).AsTask();
        }

        bool canWaitInbound = !_inboundCompleted && _inFlightInboundId == 0;
        if (canWaitInbound && _pendingInboundWait is null)
        {
            _pendingInboundWait = _inboundLines.Reader.WaitToReadAsync(_disposeCts.Token).AsTask();
        }

        Task<bool>? inboundWait = canWaitInbound ? _pendingInboundWait : null;
        if (_pendingControlWait is null && inboundWait is null)
        {
            return false;
        }

        if (_pendingControlWait is not null && inboundWait is not null)
        {
            Task<bool> completed = await Task.WhenAny(_pendingControlWait, inboundWait).ConfigureAwait(false);
            return await ConsumeWaitResultAsync(completed).ConfigureAwait(false);
        }

        return await ConsumeWaitResultAsync(_pendingControlWait ?? inboundWait!).ConfigureAwait(false);
    }

    private async Task<bool> ConsumeWaitResultAsync(Task<bool> completed)
    {
        // Completed task originates from this actor loop's own _controlCommands/_inboundLines WaitToReadAsync calls.
#pragma warning disable VSTHRD003
        bool hasData = await completed.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        if (ReferenceEquals(completed, _pendingControlWait))
        {
            _pendingControlWait = null;
            if (!hasData)
            {
                _controlCompleted = true;
            }
        }
        else
        {
            _pendingInboundWait = null;
            if (!hasData)
            {
                _inboundCompleted = true;
            }
        }

        return hasData || !_controlCompleted || !_inboundCompleted;
    }

    private async Task DispatchCommandAsync(SessionCommand command)
    {
        switch (command)
        {
            case SendCommand send:
                await HandleSendAsync(send).ConfigureAwait(false);
                break;

            case CompletedInboundLineCommand completed:
                await HandleCompletedInboundLineAsync(completed).ConfigureAwait(false);
                break;

            case ProcessExitedCommand exited:
                await HandleProcessExitedAsync(exited).ConfigureAwait(false);
                break;

            case WatchdogExpiredCommand watchdog:
                await HandleWatchdogExpiredAsync(watchdog).ConfigureAwait(false);
                break;

            case InterruptCommand interrupt:
                await HandleInterruptAsync(interrupt).ConfigureAwait(false);
                break;

            case RegisterYieldCommand yieldCmd:
                await HandleRegisterYieldAsync(yieldCmd).ConfigureAwait(false);
                break;

            case ResolveInteractionCommand resolve:
                await HandleResolveInteractionAsync(resolve).ConfigureAwait(false);
                break;

            case ReattachCommand reattach:
                await HandleReattachAsync(reattach).ConfigureAwait(false);
                break;

            case SleepCommand sleep:
                await HandleSleepAsync(sleep).ConfigureAwait(false);
                break;

            case CloseCommand close:
                await HandleCloseAsync(close).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleSendAsync(SendCommand cmd)
    {
        try
        {
            if (_closed)
            {
                throw new InvalidOperationException($"Session '{Id}' is closed.");
            }

            string sendKey = string.IsNullOrWhiteSpace(cmd.Options.IdempotencyKey)
                ? Guid.NewGuid().ToString("N")
                : cmd.Options.IdempotencyKey;

            // Idempotent SendKey check.
            if (TryGetCachedTurnResult(sendKey, out TurnResult? cached) && cached is not null)
            {
                cmd.StreamSink?.TryComplete();
                cmd.Completion.TrySetResult(cached);
                return;
            }

            SessionSnapshot snap = CurrentSnapshot;
            if (snap.AdmittedSendKeys.Contains(sendKey))
            {
                TurnResult deduped = new()
                {
                    SessionId = Id,
                    TurnId = sendKey,
                    SendKey = sendKey,
                    Outcome = TurnOutcome.Success,
                    ResponseText = string.Empty,
                    Usage = new TurnUsage(),
                    PendingInteractions = [.. snap.PendingInteractions.Values],
                };
                cmd.StreamSink?.TryComplete();
                cmd.Completion.TrySetResult(deduped);
                return;
            }

            EnforceBudgets(snap);

            await EnsureProcessAsync(requestedMode: null, cmd.CancellationToken).ConfigureAwait(false);

            await BeginPromptTurnAsync(
                cmd.Prompt,
                sendKey,
                verb: "prompt",
                cmd.Options.SenderId,
                cmd.Options.HopCount,
                cmd.Options.Timeout,
                cmd.Options,
                cmd.Completion,
                cmd.StreamSink,
                cmd.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cmd.StreamSink?.TryComplete(ex);
            cmd.Completion.TrySetException(ex);
        }
    }

    private void EnforceBudgets(SessionSnapshot snap)
    {
        if (_options.MaxTurns.HasValue && snap.CompletedTurns >= _options.MaxTurns.Value)
        {
            throw new BudgetExceededException(snap.CompletedTurns, _options.MaxTurns.Value);
        }

        if (_options.MaxCostUsd.HasValue && snap.TotalSpentUsd >= _options.MaxCostUsd.Value)
        {
            throw new BudgetExceededException(snap.TotalSpentUsd, _options.MaxCostUsd.Value);
        }
    }

    private async Task BeginPromptTurnAsync(
        PromptInput prompt,
        string sendKey,
        string verb,
        string? senderId,
        int hopCount,
        TimeSpan? turnTimeoutOverride,
        SendOptions? sendOptions,
        TaskCompletionSource<TurnResult>? completion,
        ChannelWriter<AgentEvent>? streamSink,
        CancellationToken ct)
    {
        DisposeIdleTimer();

        if (_activeTurn is not null)
        {
            throw new InvalidOperationException($"Session '{Id}' already has an active turn '{_activeTurn.TurnId}'.");
        }

        string turnId = string.Concat("turn-", Guid.NewGuid().ToString("N"));
        // One-shot check: only the first turn after Resume/Fork verifies prompt-cache reuse.
        bool checkCacheMiss = _hasPriorHistoryForNextTurn;
        _hasPriorHistoryForNextTurn = false;

        Activity? activity = StartTurnActivity();
        ActiveTurnState turnState = new(
            turnId,
            sendKey,
            completion,
            streamSink,
            activity,
            checkCacheMiss,
            _timeProvider.GetTimestamp(),
            _timeProvider.GetUtcNow())
        {
            LastPrompt = prompt,
            LastSendOptions = sendOptions,
        };
        _activeTurn = turnState;

        ArmTurnWatchdogs(turnId, turnTimeoutOverride ?? _options.DefaultTurnTimeout);

        await EmitTurnStartEventsAsync(prompt, sendKey, verb, senderId, hopCount, ct).ConfigureAwait(false);

        if (_connection is null)
        {
            throw new InvalidOperationException($"Session '{Id}' failed to open harness connection.");
        }

        await _connection.SendPromptAsync(prompt, sendKey, ct).ConfigureAwait(false);
    }

    private Activity? StartTurnActivity()
    {
        Activity? activity = AgentSdkDiagnostics.ActivitySource.StartActivity("gen_ai.turn", ActivityKind.Client);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag(AgentSdkDiagnostics.OperationNameTag, "invoke_agent");
        activity.SetTag(AgentSdkDiagnostics.ProviderNameTag, Provider.Value);
        activity.SetTag(AgentSdkDiagnostics.ConversationIdTag, Id.Value);
        if (!string.IsNullOrEmpty(CurrentSnapshot.AgentSlug))
        {
            activity.SetTag(AgentSdkDiagnostics.AgentNameTag, CurrentSnapshot.AgentSlug);
        }

        return activity;
    }

    private async Task EmitTurnStartEventsAsync(
        PromptInput prompt,
        string sendKey,
        string verb,
        string? senderId,
        int hopCount,
        CancellationToken ct)
    {
        SendAdmittedEvent admitted = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            SendKey = sendKey,
            Verb = verb,
            Text = prompt.CombinedText,
            SenderId = senderId,
            HopCount = hopCount,
        };
        await AppendDurableAsync(admitted, ct).ConfigureAwait(false);

        SessionStateChangedEvent runningState = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            State = SessionState.RunningTurn,
        };
        await AppendDurableAsync(runningState, ct).ConfigureAwait(false);
    }

    private async Task HandleInboundLineAsync(InboundLineCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch || _connection is null)
        {
            return;
        }

        ValueTask<IReadOnlyList<AgentEvent>> eventsTask;
        try
        {
            eventsTask = _connection.OnLineAsync(
                cmd.Line.LineNumber,
                cmd.Line.Payload,
                cmd.Line.ReadAtUtc,
                _disposeCts.Token);
        }
        catch (OperationCanceledException) when (!_disposeCts.IsCancellationRequested && !_closed)
        {
            return;
        }

        if (eventsTask.IsCompletedSuccessfully)
        {
            await ProcessHarnessEventsAsync(eventsTask.Result).ConfigureAwait(false);
            return;
        }

        long inFlightId = Interlocked.Increment(ref _nextInFlightInboundId);
        _inFlightInboundId = inFlightId;
        _ = CompleteInboundLineAsync(cmd.AgentEpoch, inFlightId, eventsTask);
    }

    private async Task CompleteInboundLineAsync(
        ulong agentEpoch,
        long inFlightId,
        ValueTask<IReadOnlyList<AgentEvent>> eventsTask)
    {
        try
        {
            IReadOnlyList<AgentEvent> events = await eventsTask.ConfigureAwait(false);
            EnqueueReliableControlCommand(new CompletedInboundLineCommand(agentEpoch, inFlightId, events, Error: null));
        }
        catch (Exception ex)
        {
            EnqueueReliableControlCommand(new CompletedInboundLineCommand(agentEpoch, inFlightId, Events: null, ex));
        }
    }

    private async Task HandleCompletedInboundLineAsync(CompletedInboundLineCommand cmd)
    {
        if (cmd.InFlightId == _inFlightInboundId)
        {
            _inFlightInboundId = 0;
        }

        if (cmd.AgentEpoch != _agentEpoch || _connection is null || _closed)
        {
            return;
        }

        if (cmd.Error is OperationCanceledException)
        {
            return;
        }

        if (cmd.Error is not null)
        {
            throw cmd.Error;
        }

        if (cmd.Events is not null)
        {
            await ProcessHarnessEventsAsync(cmd.Events).ConfigureAwait(false);
        }
    }

    private async Task ProcessHarnessEventsAsync(IReadOnlyList<AgentEvent> events)
    {
        foreach (AgentEvent rawEvent in events)
        {
            await ProcessHarnessEventAsync(rawEvent).ConfigureAwait(false);
        }
    }

    private async Task ProcessHarnessEventAsync(AgentEvent rawEvent)
    {
        // Volatile live-only events never touch the durable journal.
        if (rawEvent is ContentDeltaEvent or FlowControlEvent)
        {
            await PublishVolatileHarnessEventAsync(rawEvent).ConfigureAwait(false);
            return;
        }

        AgentEvent eventToPersist = rawEvent is UsageObservedEvent rawUsage
            ? NormalizeUsageEvent(rawUsage)
            : rawEvent;
        AgentEvent stored = await AppendDurableAsync(eventToPersist, _disposeCts.Token).ConfigureAwait(false);

        switch (stored)
        {
            case TranscriptItemEvent item when _activeTurn is not null:
                _activeTurn.EmittedOutput = true;
                if (item.IsCompleted
                    && string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(item.Text)
                    && _activeTurn.ResponseText.Length == 0)
                {
                    await AppendTurnResponseTextAsync(_activeTurn, item.Text).ConfigureAwait(false);
                }

                break;

            case InteractionRequestedEvent when _activeTurn is not null:
                _activeTurn.EmittedOutput = true;
                break;

            case UsageObservedEvent usage:
                await HandleUsageObservedAsync(usage).ConfigureAwait(false);
                break;

            case QuotaObservedEvent quota:
                ForwardQuotaObservation(quota);
                if (string.Equals(quota.Status, "rejected", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleQuotaRejectedAsync(quota).ConfigureAwait(false);
                }

                break;

            case TurnEvent turn when turn.IsCompleted:
                await HandleTurnCompletedAsync(turn).ConfigureAwait(false);
                break;
        }
    }

    private async Task PublishVolatileHarnessEventAsync(AgentEvent rawEvent)
    {
        SessionSnapshot snap = CurrentSnapshot;
        AgentEvent volatileEvt = rawEvent with
        {
            Sequence = 0,
            SessionId = Id,
            JournalEpoch = ResolveJournalEpoch(snap.JournalEpoch),
            WorkerEpoch = EffectiveWorkerEpoch(snap.WorkerEpoch, rawEvent.WorkerEpoch),
            AgentEpoch = _agentEpoch,
            PublishedAtUtc = _timeProvider.GetUtcNow(),
        };

        if (volatileEvt is ContentDeltaEvent delta && _activeTurn is not null)
        {
            _activeTurn.EmittedOutput = true;
            await AppendTurnResponseTextAsync(_activeTurn, delta.DeltaText).ConfigureAwait(false);
        }

        PublishVolatile(volatileEvt);
    }

    private UsageObservedEvent NormalizeUsageEvent(UsageObservedEvent usage)
    {
        IModelPricingCatalog catalog = _options.PricingCatalog ?? DefaultModelPricingCatalog.Instance;
        decimal? catalogCost = catalog.EstimateCostUsd(usage);
        ulong totalTokens = usage.InputTokens + usage.OutputTokens + usage.CacheReadTokens
            + usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;
        decimal? processDelta = ComputeProcessCostDelta(usage);

        decimal? normalizedCost = catalogCost.HasValue && (catalogCost.Value > 0m || totalTokens > 0)
            ? catalogCost.Value
            : processDelta;

        return normalizedCost == usage.EstimatedCostUsd
            ? usage
            : usage with { EstimatedCostUsd = normalizedCost };
    }

    private decimal? ComputeProcessCostDelta(UsageObservedEvent usage)
    {
        if (usage.EstimatedCostUsd is not decimal reportedCost)
        {
            return null;
        }

        if (!_options.TreatProcessCostAsCumulative || !usage.IsTurnTotal)
        {
            return reportedCost;
        }

        decimal delta = _lastCumulativeProcessCostUsd is decimal prev && reportedCost >= prev
            ? reportedCost - prev
            : reportedCost;
        _lastCumulativeProcessCostUsd = reportedCost;
        return delta;
    }

    private async Task HandleUsageObservedAsync(UsageObservedEvent usage)
    {
        RecordTokenMetrics(usage);

        if (_activeTurn is null)
        {
            return;
        }

        _activeTurn.InputTokens += usage.InputTokens;
        _activeTurn.OutputTokens += usage.OutputTokens;
        _activeTurn.CacheReadTokens += usage.CacheReadTokens;
        _activeTurn.CacheWriteTokens += usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;
        _activeTurn.LastCacheReadRatio = usage.CacheReadRatio;
        _activeTurn.SawUsage = true;
        if (usage.EstimatedCostUsd.HasValue)
        {
            _activeTurn.EstimatedCostUsd = (_activeTurn.EstimatedCostUsd ?? 0m) + usage.EstimatedCostUsd.Value;
        }

        if (_activeTurn.Activity is not null)
        {
            _activeTurn.Activity.SetTag(AgentSdkDiagnostics.InputTokensTag, usage.InputTokens);
            _activeTurn.Activity.SetTag(AgentSdkDiagnostics.OutputTokensTag, usage.OutputTokens);
            _activeTurn.Activity.SetTag(AgentSdkDiagnostics.CacheReadTokensTag, usage.CacheReadTokens);
            _activeTurn.Activity.SetTag(AgentSdkDiagnostics.CacheWriteTokensTag, usage.CacheWrite5mTokens + usage.CacheWrite1hTokens);
        }

        if (_activeTurn.CheckCacheMissOnResume
            && !_activeTurn.CacheMissWarningEmitted
            && usage.IsTurnTotal
            && usage.CacheReadRatio == 0.0)
        {
            await EmitCacheMissNoticeAsync().ConfigureAwait(false);
        }
    }

    private async Task EmitCacheMissNoticeAsync()
    {
        if (_activeTurn is not null)
        {
            _activeTurn.CacheMissWarningEmitted = true;
        }

        NoticeEvent notice = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            Level = "warning",
            Code = "cache.miss_on_resume",
            Message = "Prompt cache miss on resumed/forked turn (CacheReadRatio == 0).",
        };
        await AppendDurableAsync(notice, _disposeCts.Token).ConfigureAwait(false);
    }

    private void RecordTokenMetrics(UsageObservedEvent usage)
    {
        KeyValuePair<string, object?> providerTag = new(AgentSdkDiagnostics.ProviderNameTag, Provider.Value);
        if (usage.InputTokens > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)usage.InputTokens,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "input"));
        }

        if (usage.OutputTokens > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)usage.OutputTokens,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "output"));
        }

        if (usage.CacheReadTokens > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)usage.CacheReadTokens,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "cache_read"));
        }

        ulong cacheWrite = usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;
        if (cacheWrite > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)cacheWrite,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "cache_write"));
        }
    }

    private void ForwardQuotaObservation(QuotaObservedEvent quota)
    {
        if (_options.AccountPool is not { } pool)
        {
            return;
        }

        // Never trust an unverified provider-reported account identity over the session's active lease.
        QuotaObservedEvent trustedQuota = _activeAccountId is { } trusted
            ? quota with { AccountId = trusted }
            : quota;
        pool.RecordQuotaObservation(trustedQuota);
    }

    private async Task HandleQuotaRejectedAsync(QuotaObservedEvent quota)
    {
        ActiveTurnState? turn = _activeTurn;
        if (turn is not null && await TryPreOutputAccountFailoverAsync(turn).ConfigureAwait(false))
        {
            return;
        }

        if (turn is not null)
        {
            TurnResult result = BuildTurnResult(turn, TurnOutcome.QuotaLimit, structuredOutputJson: null);
            CompleteActiveTurn(turn, result, exception: null);
        }

        await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);

        SessionStateChangedEvent parked = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            State = SessionState.AsleepIdle,
            SleepReason = "quota",
            WakeAtUtc = quota.ResetsAtUtc,
            Detail = quota.LimitingWindow is not null
                ? string.Concat("Quota rejected (", quota.LimitingWindow, ")")
                : "Quota rejected",
        };
        await AppendDurableAsync(parked, _disposeCts.Token).ConfigureAwait(false);
    }

    private async Task<bool> TryPreOutputAccountFailoverAsync(ActiveTurnState turn)
    {
        if (turn.EmittedOutput
            || turn.HasAttemptedAccountFailover
            || !_options.AllowPreOutputAccountFailover
            || _options.AccountPool is null
            || turn.LastPrompt is null)
        {
            return false;
        }

        turn.HasAttemptedAccountFailover = true;
        AccountId? previousAccount = _activeAccountId;
        if (previousAccount is { } failedAccount)
        {
            turn.ExcludedAccounts.Add(failedAccount);
        }

        _activeAccountId = null;
        await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);

        AgentSdkDiagnostics.AccountFailovers.Add(
            1,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.AccountFailoverReasonTag, "pre_output_quota_rejected"));

        StartMode fallbackMode = _options.AllowAccountSwitchOnResume && !string.IsNullOrEmpty(CurrentSnapshot.VendorSessionId)
            ? StartMode.Resume
            : StartMode.New;
        if (fallbackMode == StartMode.Resume)
        {
            _allowAccountSwitchForNextLaunch = true;
        }

        try
        {
            await EnsureProcessAsync(fallbackMode, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (QuotaExceededException)
        {
            _allowAccountSwitchForNextLaunch = false;
            _activeAccountId = previousAccount;
            return false;
        }

        if (_connection is null)
        {
            return false;
        }

        await AppendStateEventAsync(SessionState.RunningTurn).ConfigureAwait(false);
        await _connection.SendPromptAsync(turn.LastPrompt, turn.SendKey, _disposeCts.Token).ConfigureAwait(false);
        return true;
    }

    private async Task HandleTurnCompletedAsync(TurnEvent turnEvent)
    {
        ActiveTurnState? turn = _activeTurn;
        if (turn is null)
        {
            return;
        }

        if (turn.CheckCacheMissOnResume
            && !turn.CacheMissWarningEmitted
            && turn.SawUsage
            && turn.LastCacheReadRatio == 0.0)
        {
            await EmitCacheMissNoticeAsync().ConfigureAwait(false);
        }

        TurnOutcome outcome = turn.YieldRequested ? TurnOutcome.Yielded : turnEvent.Outcome;
        _lastTurnOutcome = outcome;
        RecordTurnOperationDuration(turn, outcome);

        TurnResult result = BuildTurnResult(turn, outcome, turnEvent.StructuredOutputJson, turnEvent.DurationMs);
        Exception? failure = outcome == TurnOutcome.BudgetExceeded
            ? new BudgetExceededException(CurrentSnapshot.TotalSpentUsd, _options.MaxCostUsd ?? 0m)
            : null;

        CompleteActiveTurn(turn, result, failure);
        await TransitionAfterTurnAsync(outcome, turnEvent.QuotaResetAtUtc).ConfigureAwait(false);
    }

    private void RecordTurnOperationDuration(ActiveTurnState turn, TurnOutcome outcome)
    {
        double elapsedSeconds = _timeProvider.GetElapsedTime(turn.StartedTimestamp).TotalSeconds;
        bool isErrorOutcome = outcome is TurnOutcome.Error or TurnOutcome.ProcessExit or TurnOutcome.BudgetExceeded or TurnOutcome.QuotaLimit;
        if (isErrorOutcome)
        {
            AgentSdkDiagnostics.OperationDuration.Record(
                elapsedSeconds,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.OperationNameTag, "invoke_agent"),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ErrorTypeTag, outcome.ToString()));
        }
        else
        {
            AgentSdkDiagnostics.OperationDuration.Record(
                elapsedSeconds,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.OperationNameTag, "invoke_agent"));
        }
    }

    private async Task TransitionAfterTurnAsync(TurnOutcome outcome, DateTimeOffset? quotaResetAtUtc)
    {
        if (outcome == TurnOutcome.Yielded)
        {
            // Tear down child process immediately so parked sessions consume 0 MB of harness RAM.
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
            await AppendStateEventAsync(
                SessionState.AsleepIdle,
                sleepReason: "yield",
                detail: "Turn yielded waiting for external resolution.").ConfigureAwait(false);
            return;
        }

        if (outcome == TurnOutcome.QuotaLimit)
        {
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
            await AppendStateEventAsync(
                SessionState.AsleepIdle,
                sleepReason: "quota",
                wakeAtUtc: quotaResetAtUtc ?? CurrentSnapshot.WakeAtUtc).ConfigureAwait(false);
            return;
        }

        if (_recycleProcessAfterTurn)
        {
            _recycleProcessAfterTurn = false;
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
            if (IsWaitingForHuman())
            {
                return;
            }

            await AppendStateEventAsync(
                SessionState.AsleepIdle,
                sleepReason: "max_process_uptime",
                detail: "Child process recycled after reaching maximum uptime.").ConfigureAwait(false);
            return;
        }

        if (IsWaitingForHuman())
        {
            return;
        }

        await AppendStateEventAsync(SessionState.WarmIdle).ConfigureAwait(false);
        ArmIdleTimer();
    }

    private Task<AgentEvent> AppendStateEventAsync(
        SessionState state,
        string? sleepReason = null,
        DateTimeOffset? wakeAtUtc = null,
        string? detail = null)
    {
        SessionStateChangedEvent evt = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            State = state,
            SleepReason = sleepReason,
            WakeAtUtc = wakeAtUtc,
            Detail = detail,
        };
        return AppendDurableAsync(evt, _disposeCts.Token);
    }

    private TurnResult BuildTurnResult(
        ActiveTurnState turn,
        TurnOutcome outcome,
        string? structuredOutputJson,
        long? durationMsOverride = null)
    {
        long durationMs = durationMsOverride is > 0
            ? durationMsOverride.Value
            : (long)_timeProvider.GetElapsedTime(turn.StartedTimestamp).TotalMilliseconds;

        return new TurnResult
        {
            SessionId = Id,
            TurnId = turn.TurnId,
            SendKey = turn.SendKey,
            Outcome = outcome,
            ResponseText = turn.ResponseText.ToString(),
            StructuredOutputJson = structuredOutputJson,
            Usage = new TurnUsage
            {
                InputTokens = turn.InputTokens,
                OutputTokens = turn.OutputTokens,
                CacheReadTokens = turn.CacheReadTokens,
                CacheWriteTokens = turn.CacheWriteTokens,
                EstimatedCostUsd = turn.EstimatedCostUsd,
            },
            DurationMs = durationMs,
            PendingInteractions = [.. CurrentSnapshot.PendingInteractions.Values],
        };
    }

    private void CompleteActiveTurn(ActiveTurnState turn, TurnResult result, Exception? exception)
    {
        _activeTurn = null;
        DisposeTurnWatchdogs();
        turn.Activity?.Dispose();

        if (exception is null)
        {
            CacheTurnResult(turn.SendKey, result);
            turn.StreamSink?.TryComplete();
            turn.Completion?.TrySetResult(result);
        }
        else
        {
            turn.StreamSink?.TryComplete(exception);
            turn.Completion?.TrySetException(exception);
        }
    }

    private bool TryGetCachedTurnResult(string sendKey, out TurnResult? result)
    {
        lock (_cacheLock)
        {
            return _cachedTurnResults.TryGetValue(sendKey, out result);
        }
    }

    private void CacheTurnResult(string sendKey, TurnResult result)
    {
        int max = _options.MaxCachedTurnResults;
        if (max <= 0)
        {
            return;
        }

        lock (_cacheLock)
        {
            if (!_cachedTurnResults.ContainsKey(sendKey))
            {
                _cachedTurnOrder.Enqueue(sendKey);
            }

            _cachedTurnResults[sendKey] = result;
            while (_cachedTurnOrder.Count > max)
            {
                string oldest = _cachedTurnOrder.Dequeue();
                _cachedTurnResults.Remove(oldest);
            }
        }
    }

    private async Task AppendTurnResponseTextAsync(ActiveTurnState turn, string text)
    {
        if (turn.OutputLimitExceeded || string.IsNullOrEmpty(text))
        {
            return;
        }

        int limit = _options.MaxTurnOutputBytes > 0 ? _options.MaxTurnOutputBytes : DefaultMaxTurnOutputBytes;
        int remaining = limit - turn.ResponseText.Length;
        if (remaining <= 0)
        {
            turn.OutputLimitExceeded = true;
            await EmitOutputLimitNoticeAsync(limit).ConfigureAwait(false);
            return;
        }

        if (text.Length <= remaining)
        {
            turn.ResponseText.Append(text);
            return;
        }

        int safeLength = remaining < text.Length && char.IsHighSurrogate(text[remaining - 1])
            ? remaining - 1
            : remaining;
        if (safeLength > 0)
        {
            turn.ResponseText.Append(text.AsSpan(0, safeLength));
        }

        turn.OutputLimitExceeded = true;
        await EmitOutputLimitNoticeAsync(limit).ConfigureAwait(false);
    }

    private async Task EmitOutputLimitNoticeAsync(int limit)
    {
        NoticeEvent notice = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            Level = "warning",
            Code = "turn.output_limit_exceeded",
            Message = $"Turn response text exceeded limit ({limit} characters) and was truncated.",
        };
        await AppendDurableAsync(notice, _disposeCts.Token).ConfigureAwait(false);
    }

    private async Task HandleProcessExitedAsync(ProcessExitedCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch)
        {
            return;
        }

        TimeSpan uptime = _processStartedAtUtc.HasValue
            ? _timeProvider.GetUtcNow() - _processStartedAtUtc.Value
            : TimeSpan.Zero;
        bool isFastCrash = !_handshakeCompleted || uptime < FastCrashThreshold;
        bool excluded = cmd.ExitInfo.Reason is ProcessExitReason.Normal or ProcessExitReason.Signaled
            || _lastTurnOutcome is TurnOutcome.QuotaLimit or TurnOutcome.BudgetExceeded or TurnOutcome.Interrupted;
        bool succeeded = cmd.ExitInfo.Reason == ProcessExitReason.Normal;
        RecordCircuitOutcome(succeeded, isFastCrash, countsAsFailure: !succeeded && !excluded);
        ReleaseAdmissionSlot();

        IHarnessConnection? conn = _connection;
        await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);

        if (conn is not null)
        {
            IReadOnlyList<AgentEvent> exitEvents = conn.OnProcessExit(cmd.ExitInfo);
            foreach (AgentEvent evt in exitEvents)
            {
                await ProcessHarnessEventAsync(evt).ConfigureAwait(false);
            }
        }

        if (_activeTurn is not null)
        {
            _lastTurnOutcome = TurnOutcome.ProcessExit;
            TurnResult exitResult = BuildTurnResult(_activeTurn, TurnOutcome.ProcessExit, structuredOutputJson: null);
            CompleteActiveTurn(_activeTurn, exitResult, exception: null);
        }

        if (!_closed && CurrentSnapshot.State != SessionState.AsleepIdle && !IsWaitingForHuman())
        {
            string? redactedDetail = string.IsNullOrEmpty(cmd.ExitInfo.StderrTail)
                ? null
                : SecretRedactor.Redact(cmd.ExitInfo.StderrTail);
            SessionStateChangedEvent asleep = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                State = SessionState.AsleepIdle,
                SleepReason = "exit",
                Detail = redactedDetail,
            };
            await AppendDurableAsync(asleep, _disposeCts.Token).ConfigureAwait(false);
        }
    }

    private async Task HandleInterruptAsync(InterruptCommand cmd)
    {
        try
        {
            CancelPendingPermissionEvaluations();
            if (_connection is not null)
            {
                await _connection.CancelTurnAsync(_disposeCts.Token).ConfigureAwait(false);
            }

            cmd.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private async Task HandleRegisterYieldAsync(RegisterYieldCommand cmd)
    {
        try
        {
            if (_closed)
            {
                throw new InvalidOperationException($"Session '{Id}' is closed.");
            }

            ulong nextSeq = CurrentSnapshot.LastSequence + 1;
            string interactionId = string.Create(
                CultureInfo.InvariantCulture,
                $"{Id.Value}/a{CurrentSnapshot.AgentEpoch}/{nextSeq}");

            InteractionRequestedEvent requested = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                InteractionId = interactionId,
                Kind = cmd.Kind,
                Title = cmd.Title,
                PayloadJson = cmd.PayloadJson,
                Options = cmd.Options,
            };
            await AppendDurableAsync(requested, _disposeCts.Token).ConfigureAwait(false);

            SessionStateChangedEvent waiting = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                State = SessionState.WaitingExternal,
                Detail = cmd.Title,
            };
            await AppendDurableAsync(waiting, _disposeCts.Token).ConfigureAwait(false);

            if (_activeTurn is not null)
            {
                _activeTurn.YieldRequested = true;
            }

            cmd.Completion.TrySetResult(interactionId);
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private async Task HandleResolveInteractionAsync(ResolveInteractionCommand cmd)
    {
        try
        {
            if (_closed)
            {
                throw new InvalidOperationException($"Session '{Id}' is closed.");
            }

            InteractionResolution res = cmd.Resolution;
            if (string.IsNullOrWhiteSpace(res.InteractionId))
            {
                throw new ArgumentException("InteractionId must not be null or whitespace.", nameof(cmd));
            }

            if (IsInteractionAlreadyResolved(res.InteractionId))
            {
                cmd.Completion.TrySetResult();
                return;
            }

            PendingInteraction pending = await GetValidPendingInteractionAsync(res.InteractionId).ConfigureAwait(false);
            _ = pending;

            InteractionResolvedEvent resolved = new()
            {
                SessionId = Id,
                JournalEpoch = ResolveJournalEpoch(CurrentSnapshot.JournalEpoch),
                WorkerEpoch = EffectiveWorkerEpoch(CurrentSnapshot.WorkerEpoch, 0),
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                InteractionId = res.InteractionId,
                Outcome = res.Outcome,
                OptionId = res.OptionId,
                ResolvedBy = res.ResolvedBy,
                FeedbackJson = res.FeedbackJson,
            };
            await AppendDurableAsync(resolved, _disposeCts.Token).ConfigureAwait(false);
            TrackResolvedInteraction(res.InteractionId);
            ResumeDeferredWatchdogsIfReady();

            // Wake via StartMode.Resume if parked.
            if (_connection is null && !string.IsNullOrEmpty(CurrentSnapshot.VendorSessionId))
            {
                _pendingStartMode = StartMode.Resume;
            }

            await EnsureProcessAsync(requestedMode: null, _disposeCts.Token).ConfigureAwait(false);
            await DispatchResolutionPromptAsync(res).ConfigureAwait(false);

            cmd.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private bool IsInteractionAlreadyResolved(string interactionId) =>
        _resolvedInteractionIds.Contains(interactionId)
        || CurrentSnapshot.AdmittedSendKeys.Contains(string.Concat("resolve:", interactionId));

    private async Task<PendingInteraction> GetValidPendingInteractionAsync(string interactionId)
    {
        if (!CurrentSnapshot.PendingInteractions.TryGetValue(interactionId, out PendingInteraction? pending))
        {
            throw new KeyNotFoundException($"Unknown interaction ID '{interactionId}' for session '{Id}'.");
        }

        if (_options.InteractionAnswerTtl is TimeSpan ttl
            && ttl > TimeSpan.Zero
            && pending.RequestedAtUtc != default
            && _timeProvider.GetUtcNow() - pending.RequestedAtUtc > ttl)
        {
            NoticeEvent expired = new()
            {
                SessionId = Id,
                JournalEpoch = ResolveJournalEpoch(CurrentSnapshot.JournalEpoch),
                WorkerEpoch = EffectiveWorkerEpoch(CurrentSnapshot.WorkerEpoch, 0),
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                Level = "warning",
                Code = "interaction.expired",
                Message = $"Interaction '{interactionId}' expired after {ttl}.",
            };
            await AppendDurableAsync(expired, _disposeCts.Token).ConfigureAwait(false);
            throw new TimeoutException($"Interaction '{interactionId}' expired after {ttl}.");
        }

        return pending;
    }

    private void TrackResolvedInteraction(string interactionId)
    {
        if (!_resolvedInteractionIds.Add(interactionId))
        {
            return;
        }

        _resolvedInteractionOrder.Enqueue(interactionId);
        int maxTracked = Math.Max(_options.MaxCachedTurnResults, SessionFold.DefaultMaxAdmittedSendKeys);
        while (_resolvedInteractionOrder.Count > maxTracked)
        {
            string oldest = _resolvedInteractionOrder.Dequeue();
            _resolvedInteractionIds.Remove(oldest);
        }
    }

    private async Task DispatchResolutionPromptAsync(InteractionResolution res)
    {
        string feedback = res.FeedbackJson ?? res.OptionId ?? string.Empty;
        string wakePrompt = string.IsNullOrEmpty(feedback)
            ? string.Concat("[Interaction Resolved: ", res.Outcome, "]")
            : string.Concat("[Interaction Resolved: ", res.Outcome, "] ", feedback);
        string sendKey = string.Concat("resolve:", res.InteractionId);

        if (_activeTurn is null)
        {
            await BeginPromptTurnAsync(
                PromptInput.FromText(wakePrompt),
                sendKey,
                verb: "inbox_delivery",
                senderId: res.ResolvedBy,
                hopCount: 0,
                turnTimeoutOverride: null,
                sendOptions: null,
                completion: null,
                streamSink: null,
                _disposeCts.Token).ConfigureAwait(false);
        }
        else if (_connection is not null)
        {
            await _connection.SendPromptAsync(PromptInput.FromText(wakePrompt), sendKey, _disposeCts.Token)
                .ConfigureAwait(false);
        }
    }

    private async Task HandleSleepAsync(SleepCommand cmd)
    {
        try
        {
            if (_closed || CurrentSnapshot.State == SessionState.AsleepIdle)
            {
                cmd.Completion.TrySetResult();
                return;
            }

            // Do not interrupt an actively running turn or human wait on automatic idle timeout.
            if (string.Equals(cmd.Reason, "idle", StringComparison.Ordinal) && (_activeTurn is not null || IsWaitingForHuman()))
            {
                cmd.Completion.TrySetResult();
                return;
            }

            DisposeIdleTimer();
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
            await ExportCheckpointOnSleepAsync().ConfigureAwait(false);

            SessionStateChangedEvent asleep = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                State = SessionState.AsleepIdle,
                SleepReason = cmd.Reason,
            };
            await AppendDurableAsync(asleep, _disposeCts.Token).ConfigureAwait(false);
            cmd.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private async Task HandleCloseAsync(CloseCommand cmd)
    {
        try
        {
            if (_closed)
            {
                cmd.Completion.TrySetResult();
                return;
            }

            _closed = true;
            DisposeIdleTimer();
            FailActiveTurn(new OperationCanceledException(string.Concat("Session closed: ", cmd.Reason.ToString())));
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);

            SessionStateChangedEvent closedEvent = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                State = SessionState.Closed,
                Detail = cmd.Reason.ToString(),
            };
            await AppendDurableAsync(closedEvent, CancellationToken.None).ConfigureAwait(false);
            cmd.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private async Task EnsureProcessAsync(StartMode? requestedMode, CancellationToken ct)
    {
        if (_processHandle is not null && _connection is not null)
        {
            return;
        }

        DisposeIdleTimer();
        await AcquireAdmissionSlotAsync(ct).ConfigureAwait(false);
        try
        {
            AcquireCircuitLeases();
        }
        catch
        {
            ReleaseAdmissionSlot();
            throw;
        }

        SessionSnapshot snap = CurrentSnapshot;
        if (snap.ActiveProcess is { } activeProc && snap.AgentEpoch > 0)
        {
            try
            {
                if (await TryReattachRunningProcessAsync(snap, activeProc, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch
            {
                RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
                ReleaseAdmissionSlot();
                throw;
            }
        }

        (StartMode mode, string vendorSessionId, ulong epoch) = PrepareLaunchParameters(snap, requestedMode);
        AccountAuthMaterial? accountAuth;
        try
        {
            accountAuth = await AcquireAccountAndAuthAsync(snap, mode, ct).ConfigureAwait(false);
        }
        catch
        {
            RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
            ReleaseAccountLease();
            ReleaseAdmissionSlot();
            throw;
        }

        Directory.CreateDirectory(_options.ConfigDirectory);
        Directory.CreateDirectory(_options.TempDirectory);
        await TryImportCheckpointForResumeAsync(mode, vendorSessionId, ct).ConfigureAwait(false);

        await AppendStateEventAsync(SessionState.Starting).ConfigureAwait(false);

        HarnessStartSpec spec = BuildHarnessStartSpec(snap, mode, vendorSessionId, epoch, accountAuth);
        RecordLaunchAuthState(spec, accountAuth);
        AgentLaunchPlan plan = _options.Driver.PlanLaunch(spec);
        await LaunchAndAttachWithTimeoutAsync(spec, plan, epoch, ct).ConfigureAwait(false);
    }

    private void RecordLaunchAuthState(HarnessStartSpec spec, AccountAuthMaterial? accountAuth)
    {
        _allowAccountSwitchForNextLaunch = false;
        _launchedAccountAuth = accountAuth;
        _launchedConfigDirectory = spec.ConfigDirectory;
    }

    private async Task<AccountAuthMaterial?> AcquireAccountAndAuthAsync(
        SessionSnapshot snap,
        StartMode mode,
        CancellationToken ct)
    {
        if (_options.AccountPool is { } pool)
        {
            AccountId? preferred = _activeAccountId ?? _options.AccountId ?? snap.AccountId;
            AccountLease lease = AcquirePoolLease(pool, preferred, mode);
            _activeAccountLease = lease;
            _activeAccountId = lease.AccountId;
        }
        else
        {
            _activeAccountId = _options.AccountId ?? snap.AccountId;
        }

        if (_options.AccountCredentialStore is { } store && _activeAccountId is { } accountId)
        {
            return await store.ResolveAsync(Provider, accountId, ct).ConfigureAwait(false);
        }

        return null;
    }

    private AccountLease AcquirePoolLease(IAccountPool pool, AccountId? preferred, StartMode mode)
    {
        IReadOnlySet<AccountId>? excluded = _activeTurn?.ExcludedAccounts;
        if (pool.TryAcquire(Provider, preferred, excluded, out AccountLease? lease, out DateTimeOffset? retryAt)
            && lease is not null)
        {
            return lease;
        }

        if (mode == StartMode.Resume && _options.AllowAccountSwitchOnResume && preferred is { } stickyAccount)
        {
            HashSet<AccountId> excludedWithSticky = excluded is not null ? new HashSet<AccountId>(excluded) : [];
            excludedWithSticky.Add(stickyAccount);
            if (pool.TryAcquire(Provider, preferredAccountId: null, excludedWithSticky, out lease, out retryAt)
                && lease is not null)
            {
                _allowAccountSwitchForNextLaunch = true;
                AgentSdkDiagnostics.AccountFailovers.Add(
                    1,
                    new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
                    new KeyValuePair<string, object?>(AgentSdkDiagnostics.AccountFailoverReasonTag, "resume_cooldown"));
                return lease;
            }
        }

        throw new QuotaExceededException(
            Provider,
            preferred ?? new AccountId("pool"),
            limitingWindow: null,
            retryAt,
            $"No eligible account available for provider '{Provider.Value}'.");
    }

    private void ConfirmAccountLeaseStarted()
    {
        if (_activeAccountLease is { } lease)
        {
            _options.AccountPool?.ConfirmLaunchStarted(lease);
        }
    }

    private void ReleaseAccountLease()
    {
        AccountLease? lease = Interlocked.Exchange(ref _activeAccountLease, null);
        if (lease is not null)
        {
            _options.AccountPool?.Release(lease);
        }
    }

    private async Task AcquireAdmissionSlotAsync(CancellationToken ct)
    {
        if (_options.AdmissionController is not { } admission)
        {
            return;
        }

        AdmissionDecision decision = await admission
            .TryAdmitProcessAsync(_options.WorkingDirectory, _options.TempDirectory, ct)
            .ConfigureAwait(false);
        if (!decision.Admitted)
        {
            string reason = decision.RejectionReason ?? "Host overloaded.";
            throw new HostAdmissionRejectedException(reason, decision.RetryAfter, $"Process launch rejected: {reason}");
        }

        Volatile.Write(ref _admissionSlotHeld, 1);
    }

    private void ReleaseAdmissionSlot()
    {
        if (Interlocked.Exchange(ref _admissionSlotHeld, 0) != 0)
        {
            _options.AdmissionController?.ReleaseProcessSlot();
        }
    }

    private void AcquireCircuitLeases()
    {
        if (_options.CrashLoopBreaker is not { } breaker)
        {
            return;
        }

        string providerKey = $"provider:{Provider.Value}";
        if (!breaker.TryAcquireAttempt(providerKey, out CircuitLease? providerLease, out DateTimeOffset? providerRetry))
        {
            throw new ProcessCircuitOpenException(
                providerKey,
                providerRetry,
                $"Crash-loop circuit breaker is open for provider '{Provider.Value}'.");
        }

        string sessionKey = $"session:{Id.Value}";
        if (!breaker.TryAcquireAttempt(sessionKey, out CircuitLease? sessionLease, out DateTimeOffset? sessionRetry))
        {
            if (providerLease is not null)
            {
                breaker.RecordOutcome(providerLease, succeeded: false, isFastCrash: false, countsAsFailure: false);
            }

            throw new ProcessCircuitOpenException(
                sessionKey,
                sessionRetry,
                $"Crash-loop circuit breaker is open for session '{Id.Value}'.");
        }

        _providerCircuitLease = providerLease;
        _sessionCircuitLease = sessionLease;
    }

    private void RecordCircuitOutcome(bool succeeded, bool isFastCrash, bool countsAsFailure)
    {
        CircuitLease? sessionLease = Interlocked.Exchange(ref _sessionCircuitLease, null);
        CircuitLease? providerLease = Interlocked.Exchange(ref _providerCircuitLease, null);
        if (_options.CrashLoopBreaker is not { } breaker)
        {
            return;
        }

        if (sessionLease is not null)
        {
            breaker.RecordOutcome(sessionLease, succeeded, isFastCrash, countsAsFailure);
        }

        if (providerLease is not null)
        {
            breaker.RecordOutcome(providerLease, succeeded, isFastCrash, countsAsFailure);
        }
    }

    private async Task LaunchAndAttachWithTimeoutAsync(
        HarnessStartSpec spec,
        AgentLaunchPlan plan,
        ulong epoch,
        CancellationToken ct)
    {
        (CancellationTokenSource? timeoutCts, CancellationTokenSource? linkedCts, CancellationToken handshakeCt) =
            CreateTimeoutToken(_options.HandshakeTimeout, ct);
        IProcessHandle? handle = null;
        try
        {
            handle = await _options.ProcessHost.LaunchAsync(
                new ProcessLaunchRequest(Id, epoch, plan),
                handshakeCt).ConfigureAwait(false);
            IHarnessConnection connection = await OpenHarnessConnectionOrDisposeAsync(spec, handle, handshakeCt)
                .ConfigureAwait(false);
            handle = null; // Ownership transferred to AttachRunningProcessAsync.
            await AttachRunningProcessAsync(connection, epoch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
        {
            RecordWatchdogKill("handshake_timeout");
            RecordCircuitOutcome(succeeded: false, isFastCrash: true, countsAsFailure: true);
            ReleaseAccountLease();
            ReleaseAdmissionSlot();
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            throw new TimeoutException($"Harness handshake timed out after {_options.HandshakeTimeout}.", ex);
        }
        catch (Exception ex)
        {
            bool callerCanceled = ex is OperationCanceledException && ct.IsCancellationRequested;
            RecordCircuitOutcome(succeeded: false, isFastCrash: true, countsAsFailure: !callerCanceled);
            ReleaseAccountLease();
            ReleaseAdmissionSlot();
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    private (CancellationTokenSource? TimeoutCts, CancellationTokenSource? LinkedCts, CancellationToken Token) CreateTimeoutToken(
        TimeSpan timeout,
        CancellationToken outerCt)
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            return (null, null, outerCt);
        }

        CancellationTokenSource timeoutCts = new(timeout, _timeProvider);
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt, timeoutCts.Token);
        return (timeoutCts, linkedCts, linkedCts.Token);
    }

    private (StartMode Mode, string VendorSessionId, ulong Epoch) PrepareLaunchParameters(
        SessionSnapshot snap,
        StartMode? requestedMode)
    {
        StartMode mode = requestedMode ?? _pendingStartMode ?? (string.IsNullOrEmpty(snap.VendorSessionId) ? StartMode.New : StartMode.Resume);
        _pendingStartMode = null;

        if (mode == StartMode.Resume && string.IsNullOrEmpty(snap.VendorSessionId))
        {
            mode = StartMode.New;
        }

        if (mode == StartMode.Fork && string.IsNullOrEmpty(_sourceVendorSessionId))
        {
            throw new InvalidOperationException("SourceVendorSessionId is required when starting a session with StartMode.Fork.");
        }

        string vendorSessionId = mode == StartMode.Resume
            ? snap.VendorSessionId!
            : Guid.NewGuid().ToString("D");

        if (mode is StartMode.Resume or StartMode.Fork
            && (snap.CompletedTurns > 0 || _options.SourceCompletedTurns > 0))
        {
            _hasPriorHistoryForNextTurn = true;
        }

        _agentEpoch++;
        _lastCumulativeProcessCostUsd = null;
        return (mode, vendorSessionId, _agentEpoch);
    }

    private HarnessStartSpec BuildHarnessStartSpec(
        SessionSnapshot snap,
        StartMode mode,
        string vendorSessionId,
        ulong epoch,
        AccountAuthMaterial? accountAuth) => new()
        {
            SessionId = Id,
            VendorSessionId = vendorSessionId,
            SourceVendorSessionId = mode == StartMode.Fork ? _sourceVendorSessionId : null,
            Mode = mode,
            AgentEpoch = epoch,
            WorkingDirectory = _options.WorkingDirectory,
            ConfigDirectory = _options.ConfigDirectory,
            TempDirectory = _options.TempDirectory,
            Model = _options.Model,
            Effort = _options.Effort,
            SystemPromptSnapshot = _options.SystemPromptSnapshot,
            Bundle = _options.Bundle,
            DisableBackgroundTasks = _options.DisableBackgroundTasks,
            AllowedTools = _options.AllowedTools,
            DisallowedTools = _options.DisallowedTools,
            McpServers = _options.McpServers,
            OutputJsonSchema = _options.OutputJsonSchema,
            AccountId = _activeAccountId ?? _options.AccountId ?? snap.AccountId,
            AccountAuth = accountAuth,
            AllowAccountSwitchOnResume = _allowAccountSwitchForNextLaunch,
        };

    private async Task<IHarnessConnection> OpenHarnessConnectionOrDisposeAsync(
        HarnessStartSpec spec,
        IProcessHandle handle,
        CancellationToken ct)
    {
        try
        {
            IHarnessConnection connection = await _options.Driver.OpenConnectionAsync(
                spec,
                handle,
                _permissionCallback,
                ct).ConfigureAwait(false);
            _processHandle = handle;
            return connection;
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task HandleReattachAsync(ReattachCommand cmd)
    {
        try
        {
            if (_closed)
            {
                cmd.Completion.TrySetResult(false);
                return;
            }

            if (_processHandle is not null && _connection is not null)
            {
                cmd.Completion.TrySetResult(true);
                return;
            }

            SessionSnapshot snap = CurrentSnapshot;
            if (snap.ActiveProcess is not { } activeProc || snap.AgentEpoch == 0)
            {
                cmd.Completion.TrySetResult(false);
                return;
            }

            DisposeIdleTimer();
            await AcquireAdmissionSlotAsync(cmd.CancellationToken).ConfigureAwait(false);
            try
            {
                AcquireCircuitLeases();
            }
            catch
            {
                ReleaseAdmissionSlot();
                cmd.Completion.TrySetResult(false);
                return;
            }

            bool reattached = await TryReattachRunningProcessAsync(snap, activeProc, cmd.CancellationToken)
                .ConfigureAwait(false);
            if (!reattached)
            {
                RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
                ReleaseAdmissionSlot();
            }

            cmd.Completion.TrySetResult(reattached);
        }
        catch (OperationCanceledException ex) when (cmd.CancellationToken.IsCancellationRequested)
        {
            RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
            ReleaseAdmissionSlot();
            cmd.Completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception)
        {
            RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
            ReleaseAdmissionSlot();
            cmd.Completion.TrySetResult(false);
        }
    }

    private async Task<bool> TryReattachRunningProcessAsync(
        SessionSnapshot snap,
        ProcessIdentity activeProc,
        CancellationToken ct)
    {
        IProcessHandle? handle = await ProbeReattachHandleAsync(snap.AgentEpoch, activeProc, ct)
            .ConfigureAwait(false);
        AgentSdkDiagnostics.ProcessReattaches.Add(
            1,
            new KeyValuePair<string, object?>(
                AgentSdkDiagnostics.ReattachOutcomeTag,
                handle is not null ? "succeeded" : "missed"));

        if (handle is null)
        {
            return false;
        }

        try
        {
            ulong afterLine = Volatile.Read(ref _lastProcessedSourceLine);
            StartMode mode = string.IsNullOrEmpty(snap.VendorSessionId) ? StartMode.New : StartMode.Resume;
            string vendorSessionId = snap.VendorSessionId ?? Guid.NewGuid().ToString("D");
            HarnessStartSpec spec = BuildHarnessStartSpec(snap, mode, vendorSessionId, snap.AgentEpoch, accountAuth: null) with
            {
                IsReattach = true,
            };

            IHarnessConnection connection = await _options.Driver.OpenConnectionAsync(
                spec,
                handle,
                _permissionCallback,
                ct).ConfigureAwait(false);

            _processHandle = handle;
            handle = null; // Ownership transferred.
            await AttachReattachedProcessAsync(connection, snap.AgentEpoch, afterLine, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception)
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
            else if (_processHandle is not null || _connection is not null)
            {
                await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);
            }

            return false;
        }
    }

    private async Task<IProcessHandle?> ProbeReattachHandleAsync(
        ulong agentEpoch,
        ProcessIdentity activeProc,
        CancellationToken ct)
    {
        try
        {
            ulong afterLine = Volatile.Read(ref _lastProcessedSourceLine);
            if (_options.ProcessHost is IReattachableProcessHost reattachable)
            {
                return await reattachable.TryReattachAsync(
                    new ProcessReattachRequest(Id, agentEpoch, afterLine, activeProc),
                    ct).ConfigureAwait(false);
            }

            return await _options.ProcessHost.TryReattachAsync(Id, agentEpoch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ProcessIdentity GetHandleIdentity(IProcessHandle handle) =>
        handle is ISupervisedProcessHandle supervised
            ? supervised.Identity
            : new ProcessIdentity(handle.ProcessId, 0);

    private async Task AttachReattachedProcessAsync(
        IHarnessConnection connection,
        ulong epoch,
        ulong afterLine,
        CancellationToken ct)
    {
        IProcessHandle handle = _processHandle!;
        _connection = connection;
        _processStartedAtUtc = _timeProvider.GetUtcNow();
        _handshakeCompleted = true;
        _recycleProcessAfterTurn = false;
        _lastTurnOutcome = null;

        await AppendProcessEventAsync(
            "reattached",
            handle.ProcessId,
            connection.VendorSessionId,
            epoch,
            ct,
            GetHandleIdentity(handle)).ConfigureAwait(false);
        ConfirmAccountLeaseStarted();

        StartProcessPumpsAndTimers(handle, epoch, afterLine);
        EmitFlowControlEvent("replay_complete", $"Reattached at line {afterLine}.");
        await AppendStateEventAsync(SessionState.WarmIdle).ConfigureAwait(false);
        ArmIdleTimer();
    }

    private void StartProcessPumpsAndTimers(IProcessHandle handle, ulong epoch, ulong afterLine)
    {
        CancellationTokenSource pumpCts = new();
        _processPumpCts = pumpCts;
        _linePumpTask = Task.Run(() => PumpLinesAsync(handle, epoch, afterLine, pumpCts.Token), CancellationToken.None);
        _exitWatchTask = Task.Run(() => WatchExitAsync(handle, epoch, pumpCts.Token), CancellationToken.None);
        ArmProcessUptimeTimer(epoch);
    }

    private async Task AttachRunningProcessAsync(
        IHarnessConnection connection,
        ulong epoch,
        CancellationToken ct)
    {
        IProcessHandle handle = _processHandle!;
        _connection = connection;
        _processStartedAtUtc = _timeProvider.GetUtcNow();
        _handshakeCompleted = true;
        _recycleProcessAfterTurn = false;
        _lastTurnOutcome = null;
        Volatile.Write(ref _lastProcessedSourceLine, 0);

        ProcessIdentity identity = GetHandleIdentity(handle);
        await AppendProcessEventAsync("spawned", handle.ProcessId, connection.VendorSessionId, epoch, ct, identity).ConfigureAwait(false);
        await AppendProcessEventAsync("ready", handle.ProcessId, connection.VendorSessionId, epoch, ct, identity).ConfigureAwait(false);
        ConfirmAccountLeaseStarted();

        StartProcessPumpsAndTimers(handle, epoch, afterLine: 0);
        await AppendStateEventAsync(SessionState.WarmIdle).ConfigureAwait(false);
        ArmIdleTimer();
    }

    private Task<AgentEvent> AppendProcessEventAsync(
        string phase,
        int processId,
        string? vendorSessionId,
        ulong epoch,
        CancellationToken ct,
        ProcessIdentity? processIdentity = null)
    {
        AgentProcessEvent evt = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = epoch,
            EventId = NextEventId(sourceLine: 0),
            Phase = phase,
            ProcessId = processId,
            ProcessIdentity = processIdentity,
            VendorSessionId = vendorSessionId,
        };
        return AppendDurableAsync(evt, ct);
    }

    private async Task PumpLinesAsync(IProcessHandle handle, ulong epoch, ulong afterLine, CancellationToken ct)
    {
        try
        {
            await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine, ct).ConfigureAwait(false))
            {
                await _inboundLines.Writer.WriteAsync(new InboundLineCommand(epoch, line), ct).ConfigureAwait(false);
                AdvanceLastProcessedSourceLine(line.LineNumber);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private void AdvanceLastProcessedSourceLine(ulong lineNumber)
    {
        while (true)
        {
            ulong current = Volatile.Read(ref _lastProcessedSourceLine);
            if (lineNumber <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastProcessedSourceLine, lineNumber, current) == current)
            {
                return;
            }
        }
    }

    private async Task WatchExitAsync(IProcessHandle handle, ulong epoch, CancellationToken ct)
    {
        try
        {
            ProcessExitInfo exit = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            await _controlCommands.Writer.WriteAsync(new ProcessExitedCommand(epoch, exit), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task CloseProcessAsync(bool emitExitEvent)
    {
        DisposeProcessUptimeTimer();
        IHarnessConnection? conn = _connection;
        IProcessHandle? handle = _processHandle;
        CancellationTokenSource? pumpCts = _processPumpCts;
        Task? linePump = _linePumpTask;
        Task? exitWatch = _exitWatchTask;

        _connection = null;
        _processHandle = null;
        _processPumpCts = null;
        _linePumpTask = null;
        _exitWatchTask = null;
        _inFlightInboundId = 0;
        _processStartedAtUtc = null;
        _handshakeCompleted = false;
        _recycleProcessAfterTurn = false;
        CancelPendingPermissionEvaluations();

        if (pumpCts is not null)
        {
            await pumpCts.CancelAsync().ConfigureAwait(false);
        }

        if (conn is not null)
        {
            try
            {
                await conn.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (handle is not null)
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }

        await AwaitQuietlyAsync(linePump).ConfigureAwait(false);
        await AwaitQuietlyAsync(exitWatch).ConfigureAwait(false);

        pumpCts?.Dispose();
        await CommitRefreshedAuthFileIfChangedAsync().ConfigureAwait(false);
        RecordCircuitOutcome(succeeded: true, isFastCrash: false, countsAsFailure: false);
        ReleaseAccountLease();
        ReleaseAdmissionSlot();

        if (emitExitEvent && handle is not null)
        {
            await EmitNormalExitEventAsync(handle.ProcessId).ConfigureAwait(false);
        }
    }

    private async Task CommitRefreshedAuthFileIfChangedAsync()
    {
        AccountAuthMaterial? launchedAuth = Interlocked.Exchange(ref _launchedAccountAuth, null);
        string? configDir = Interlocked.Exchange(ref _launchedConfigDirectory, null);
        if (launchedAuth is not { Kind: AccountAuthKind.AuthFile }
            || string.IsNullOrWhiteSpace(configDir)
            || _activeAccountId is not { } accountId)
        {
            return;
        }

        byte[]? updatedBytes = _options.Driver.TryReadRefreshedAuthFile(configDir, launchedAuth);
        if (updatedBytes is not { Length: > 0 })
        {
            return;
        }

        if (_options.OAuthRefreshCoordinator is { } coordinator)
        {
            _ = await coordinator.RefreshSingleFlightAsync(
                Provider,
                accountId,
                (current, _) => Task.FromResult(new OAuthRefreshResult(
                    OAuthRefreshStatus.Refreshed,
                    (current ?? launchedAuth) with { SecretBytes = updatedBytes })),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (_options.AccountCredentialStore is { } store)
        {
            _ = await store.TryCommitRefreshedAsync(
                launchedAuth with { SecretBytes = updatedBytes },
                launchedAuth.VersionTag,
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task EmitNormalExitEventAsync(int processId)
    {
        AgentProcessEvent exited = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            Phase = "exited",
            ProcessId = processId,
            VendorSessionId = CurrentSnapshot.VendorSessionId,
            ExitReason = ProcessExitReason.Normal,
            ExitCode = 0,
        };
        _ = await AppendDurableAsync(exited, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task AwaitQuietlyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
#pragma warning disable VSTHRD003
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<AgentEvent> AppendDurableAsync(AgentEvent rawEvent, CancellationToken ct)
    {
        SessionSnapshot current = CurrentSnapshot;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        AgentEvent normalized = rawEvent with
        {
            SessionId = Id,
            JournalEpoch = ResolveJournalEpoch(current.JournalEpoch),
            WorkerEpoch = EffectiveWorkerEpoch(current.WorkerEpoch, rawEvent.WorkerEpoch),
            AgentEpoch = rawEvent.AgentEpoch == 0 ? _agentEpoch : rawEvent.AgentEpoch,
            PublishedAtUtc = rawEvent.PublishedAtUtc == default ? now : rawEvent.PublishedAtUtc,
            SourceTimestampUtc = rawEvent.SourceTimestampUtc == default ? now : rawEvent.SourceTimestampUtc,
            EventId = string.IsNullOrEmpty(rawEvent.EventId) ? NextEventId(rawEvent.SourceLine) : rawEvent.EventId,
        };

        AgentEvent stored = await _options.Journal.AppendAsync(normalized, current.LastSequence, ct).ConfigureAwait(false);
        int maxKeys = _options.MaxAdmittedSendKeys > 0 ? _options.MaxAdmittedSendKeys : SessionFold.DefaultMaxAdmittedSendKeys;
        bool evictedSendKey = stored is SendAdmittedEvent admitted
            && !string.IsNullOrEmpty(admitted.SendKey)
            && !current.AdmittedSendKeys.Contains(admitted.SendKey)
            && current.AdmittedSendKeys.Count >= maxKeys;
        bool sequenceGap = stored.Sequence > current.LastSequence + 1;

        SessionSnapshot next = SessionFold.Apply(current, stored, treatProcessCostAsCumulative: false, maxKeys);
        Interlocked.Exchange(ref _currentSnapshot, next);
        await _options.Registry.SaveAsync(next, ct).ConfigureAwait(false);

        _activeTurn?.StreamSink?.TryWrite(stored);
        if (evictedSendKey)
        {
            EmitFlowControlEvent("evicted", $"Evicted oldest admitted send key to retain at most {maxKeys}.");
        }

        if (sequenceGap)
        {
            EmitFlowControlEvent("resync_required", $"Sequence gap detected ({current.LastSequence} -> {stored.Sequence}).");
        }

        return stored;
    }

    private void EmitFlowControlEvent(string kind, string? detail = null)
    {
        SessionSnapshot current = CurrentSnapshot;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        PublishVolatile(new FlowControlEvent
        {
            SessionId = Id,
            Sequence = 0,
            JournalEpoch = ResolveJournalEpoch(current.JournalEpoch),
            WorkerEpoch = EffectiveWorkerEpoch(current.WorkerEpoch, 0),
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            PublishedAtUtc = now,
            SourceTimestampUtc = now,
            Kind = kind,
            HeadSequence = current.LastSequence,
            Detail = detail,
        });
    }

    private static SessionSnapshot NormalizeInitialSnapshot(SessionSnapshot snapshot, ulong configuredWorkerEpoch)
    {
        string journalEpoch = ResolveJournalEpoch(snapshot.JournalEpoch);
        ulong workerEpoch = configuredWorkerEpoch > snapshot.WorkerEpoch
            ? configuredWorkerEpoch
            : snapshot.WorkerEpoch;
        return string.Equals(journalEpoch, snapshot.JournalEpoch, StringComparison.Ordinal) && workerEpoch == snapshot.WorkerEpoch
            ? snapshot
            : snapshot with { JournalEpoch = journalEpoch, WorkerEpoch = workerEpoch };
    }

    private static string ResolveJournalEpoch(string? journalEpoch) =>
        string.IsNullOrWhiteSpace(journalEpoch) ? "j1" : journalEpoch;

    private ulong EffectiveWorkerEpoch(ulong snapshotWorkerEpoch, ulong eventWorkerEpoch) =>
        Math.Max(_options.WorkerEpoch, Math.Max(snapshotWorkerEpoch, eventWorkerEpoch));

    private bool IsWaitingForHuman()
    {
        SessionSnapshot snap = CurrentSnapshot;
        return snap.State == SessionState.WaitingExternal || snap.PendingInteractions.Count > 0;
    }

    private void PublishVolatile(AgentEvent volatileEvent)
    {
        _inMemoryStore?.PublishLive(volatileEvent);
        if (_activeTurn?.StreamSink is { } sink && !sink.TryWrite(volatileEvent))
        {
            string kind = volatileEvent is FlowControlEvent fc ? fc.Kind : "content_delta";
            AgentSdkDiagnostics.FlowControlDrops.Add(
                1,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.FlowControlKindTag, kind));
        }
    }

    private void ArmIdleTimer()
    {
        DisposeIdleTimer();

        if (_options.IdleSleepTimeout is not TimeSpan timeout
            || timeout <= TimeSpan.Zero
            || timeout == Timeout.InfiniteTimeSpan
            || _closed
            || _processHandle is null)
        {
            return;
        }

        _idleTimer = _timeProvider.CreateTimer(OnIdleTimerFired, state: null, timeout, Timeout.InfiniteTimeSpan);
    }

    private void ArmTurnWatchdogs(string turnId, TimeSpan turnTimeout)
    {
        DisposeTurnWatchdogs();
        ulong epoch = _agentEpoch;

        if (_options.TurnStallTimeout > TimeSpan.Zero && _options.TurnStallTimeout != Timeout.InfiniteTimeSpan)
        {
            _stallTimer = _timeProvider.CreateTimer(
                _ => EnqueueReliableControlCommand(new WatchdogExpiredCommand(epoch, WatchdogReason.TurnStall, turnId)),
                state: null,
                _options.TurnStallTimeout,
                Timeout.InfiniteTimeSpan);
        }

        if (turnTimeout > TimeSpan.Zero && turnTimeout != Timeout.InfiniteTimeSpan)
        {
            _turnTimeoutTimer = _timeProvider.CreateTimer(
                _ => EnqueueReliableControlCommand(new WatchdogExpiredCommand(epoch, WatchdogReason.TurnTimeout, turnId)),
                state: null,
                turnTimeout,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void ArmProcessUptimeTimer(ulong epoch)
    {
        DisposeProcessUptimeTimer();
        if (_options.MaxProcessUptime is { } maxUptime
            && maxUptime > TimeSpan.Zero
            && maxUptime != Timeout.InfiniteTimeSpan)
        {
            _processUptimeTimer = _timeProvider.CreateTimer(
                _ => EnqueueReliableControlCommand(new WatchdogExpiredCommand(epoch, WatchdogReason.MaxProcessUptime, TurnId: null)),
                state: null,
                maxUptime,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void ArmSessionLifetimeTimer()
    {
        if (_options.MaxSessionLifetime is { } maxLife
            && maxLife > TimeSpan.Zero
            && maxLife != Timeout.InfiniteTimeSpan)
        {
            _sessionLifetimeTimer = _timeProvider.CreateTimer(
                _ => EnqueueReliableControlCommand(new WatchdogExpiredCommand(0, WatchdogReason.MaxSessionLifetime, TurnId: null)),
                state: null,
                maxLife,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void RearmStallTimer(ulong epoch, string turnId, TimeSpan delay)
    {
        Interlocked.Exchange(ref _stallTimer, null)?.Dispose();
        TimeSpan safeDelay = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(50);
        _stallTimer = _timeProvider.CreateTimer(
            _ => EnqueueReliableControlCommand(new WatchdogExpiredCommand(epoch, WatchdogReason.TurnStall, turnId)),
            state: null,
            safeDelay,
            Timeout.InfiniteTimeSpan);
    }

    private async Task HandleWatchdogExpiredAsync(WatchdogExpiredCommand cmd)
    {
        if (_closed)
        {
            return;
        }

        switch (cmd.Reason)
        {
            case WatchdogReason.TurnStall:
                await HandleTurnStallCheckAsync(cmd).ConfigureAwait(false);
                break;

            case WatchdogReason.TurnTimeout when cmd.AgentEpoch == _agentEpoch
                && _activeTurn is { } timedOutTurn
                && string.Equals(timedOutTurn.TurnId, cmd.TurnId, StringComparison.Ordinal):
                await HandleTurnTimeoutAsync(timedOutTurn).ConfigureAwait(false);
                break;

            case WatchdogReason.MaxProcessUptime when cmd.AgentEpoch == _agentEpoch && _processHandle is not null:
                await HandleMaxProcessUptimeAsync().ConfigureAwait(false);
                break;

            case WatchdogReason.MaxSessionLifetime:
                await HandleMaxSessionLifetimeAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleTurnTimeoutAsync(ActiveTurnState timedOutTurn)
    {
        if (IsWaitingForHuman())
        {
            _turnTimeoutDeferred = true;
            Interlocked.Exchange(ref _turnTimeoutTimer, null)?.Dispose();
            EmitFlowControlEvent("heartbeat", "Turn timeout deferred while waiting for external interaction.");
            return;
        }

        await EscalateWatchdogKillAsync("turn_timeout", $"Turn '{timedOutTurn.TurnId}' exceeded wall-clock timeout.").ConfigureAwait(false);
    }

    private async Task HandleMaxProcessUptimeAsync()
    {
        RecordWatchdogKill("max_process_uptime");
        if (_activeTurn is not null)
        {
            _recycleProcessAfterTurn = true;
            return;
        }

        await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
        if (!IsWaitingForHuman())
        {
            await AppendStateEventAsync(SessionState.AsleepIdle, sleepReason: "max_process_uptime").ConfigureAwait(false);
        }
    }

    private async Task HandleMaxSessionLifetimeAsync()
    {
        if (IsWaitingForHuman())
        {
            _sessionLifetimeDeferred = true;
            Interlocked.Exchange(ref _sessionLifetimeTimer, null)?.Dispose();
            EmitFlowControlEvent("heartbeat", "Session lifetime deferred while waiting for external interaction.");
            return;
        }

        RecordWatchdogKill("max_session_lifetime");
        _closed = true;
        DisposeAllTimers();
        FailActiveTurn(new TimeoutException("Session reached maximum lifetime."));
        await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
        await AppendStateEventAsync(SessionState.Closed, detail: "max_session_lifetime").ConfigureAwait(false);
    }

    private void ResumeDeferredWatchdogsIfReady()
    {
        if (IsWaitingForHuman() || _closed)
        {
            return;
        }

        if (_sessionLifetimeDeferred)
        {
            _sessionLifetimeDeferred = false;
            ArmSessionLifetimeTimer();
        }

        if (_activeTurn is { } turn && (_stallCheckDeferred || _turnTimeoutDeferred))
        {
            _stallCheckDeferred = false;
            _turnTimeoutDeferred = false;
            TimeSpan turnTimeout = turn.LastSendOptions?.Timeout ?? _options.DefaultTurnTimeout;
            ArmTurnWatchdogs(turn.TurnId, turnTimeout);
        }
    }

    private async Task HandleTurnStallCheckAsync(WatchdogExpiredCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch
            || _activeTurn is not { } turn
            || !string.Equals(turn.TurnId, cmd.TurnId, StringComparison.Ordinal))
        {
            return;
        }

        if (IsWaitingForHuman())
        {
            _stallCheckDeferred = true;
            Interlocked.Exchange(ref _stallTimer, null)?.Dispose();
            EmitFlowControlEvent("heartbeat", "Turn stall watchdog deferred while waiting for external interaction.");
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (Volatile.Read(ref _activePermissionCallbacks) > 0)
        {
            long ticks = Interlocked.Read(ref _permissionStartedAtUtcTicks);
            DateTimeOffset started = ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : now;
            TimeSpan permElapsed = now - started;
            if (permElapsed < _options.PermissionEvaluationTimeout)
            {
                RearmStallTimer(cmd.AgentEpoch, turn.TurnId, _options.PermissionEvaluationTimeout - permElapsed);
                return;
            }

            await EscalateWatchdogKillAsync("permission_timeout", $"Permission callback timed out during turn '{turn.TurnId}'.").ConfigureAwait(false);
            return;
        }

        DateTimeOffset lastActivity = _processHandle?.LastIoActivityUtc ?? turn.StartedAtUtc;
        TimeSpan idleElapsed = now - lastActivity;
        if (idleElapsed < _options.TurnStallTimeout)
        {
            RearmStallTimer(cmd.AgentEpoch, turn.TurnId, _options.TurnStallTimeout - idleElapsed);
            return;
        }

        await EscalateWatchdogKillAsync("turn_stall", $"Turn '{turn.TurnId}' stalled without I/O activity for {idleElapsed}.").ConfigureAwait(false);
    }

    private async Task EscalateWatchdogKillAsync(string reasonTag, string message)
    {
        RecordWatchdogKill(reasonTag);
        NoticeEvent notice = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            Level = "warning",
            Code = $"watchdog.{reasonTag}",
            Message = SecretRedactor.Redact(message),
        };
        await AppendDurableAsync(notice, _disposeCts.Token).ConfigureAwait(false);

        TimeSpan uptime = _processStartedAtUtc.HasValue
            ? _timeProvider.GetUtcNow() - _processStartedAtUtc.Value
            : TimeSpan.Zero;
        RecordCircuitOutcome(succeeded: false, isFastCrash: !_handshakeCompleted || uptime < FastCrashThreshold, countsAsFailure: true);

        await TerminateWithEscalationAsync(_connection, _processHandle).ConfigureAwait(false);
        await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);

        if (_activeTurn is { } turn)
        {
            _lastTurnOutcome = TurnOutcome.Error;
            RecordTurnOperationDuration(turn, TurnOutcome.Error);
            CompleteActiveTurn(turn, BuildTurnResult(turn, TurnOutcome.Error, structuredOutputJson: null), new TimeoutException(message));
        }

        if (!_closed && CurrentSnapshot.State != SessionState.AsleepIdle && !IsWaitingForHuman())
        {
            await AppendStateEventAsync(
                SessionState.AsleepIdle,
                sleepReason: reasonTag,
                detail: SecretRedactor.Redact(message)).ConfigureAwait(false);
        }
    }

    private async Task TerminateWithEscalationAsync(IHarnessConnection? conn, IProcessHandle? handle)
    {
        if (conn is not null)
        {
            try
            {
                await conn.CancelTurnAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (handle is null)
        {
            return;
        }

        if (await WaitForProcessExitOrDelayAsync(handle, KillGracePeriod).ConfigureAwait(false))
        {
            return;
        }

        await SendSignalQuietlyAsync(handle, ProcessSignal.Terminate).ConfigureAwait(false);
        if (await WaitForProcessExitOrDelayAsync(handle, TerminateGracePeriod).ConfigureAwait(false))
        {
            return;
        }

        await SendSignalQuietlyAsync(handle, ProcessSignal.Kill).ConfigureAwait(false);
    }

    private async Task<bool> WaitForProcessExitOrDelayAsync(IProcessHandle handle, TimeSpan delay)
    {
        try
        {
            Task<ProcessExitInfo> exitTask = handle.WaitForExitAsync(_disposeCts.Token);
            Task delayTask = Task.Delay(delay, _timeProvider, _disposeCts.Token);
            Task finished = await Task.WhenAny(exitTask, delayTask).ConfigureAwait(false);
            return ReferenceEquals(finished, exitTask);
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    private async Task SendSignalQuietlyAsync(IProcessHandle handle, ProcessSignal signal)
    {
        try
        {
            await handle.SignalAsync(signal, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void RecordWatchdogKill(string reasonTag)
    {
        AgentSdkDiagnostics.ProcessWatchdogKills.Add(
            1,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.WatchdogReasonTag, reasonTag));
    }

    private void DisposeIdleTimer()
    {
        Interlocked.Exchange(ref _idleTimer, null)?.Dispose();
    }

    private void DisposeTurnWatchdogs()
    {
        Interlocked.Exchange(ref _stallTimer, null)?.Dispose();
        Interlocked.Exchange(ref _turnTimeoutTimer, null)?.Dispose();
    }

    private void DisposeProcessUptimeTimer()
    {
        Interlocked.Exchange(ref _processUptimeTimer, null)?.Dispose();
    }

    private void DisposeAllTimers()
    {
        DisposeIdleTimer();
        DisposeTurnWatchdogs();
        DisposeProcessUptimeTimer();
        Interlocked.Exchange(ref _sessionLifetimeTimer, null)?.Dispose();
    }

    private void OnIdleTimerFired(object? state)
    {
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueReliableControlCommand(new SleepCommand("idle", tcs));
    }

    private void EnqueueReliableControlCommand(SessionCommand command)
    {
        if (_controlCommands.Writer.TryWrite(command))
        {
            return;
        }

        _ = WriteControlCommandFallbackAsync(command);
    }

    private async Task WriteControlCommandFallbackAsync(SessionCommand command)
    {
        try
        {
            await _controlCommands.Writer.WriteAsync(command, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private void FailActiveTurn(Exception ex)
    {
        ActiveTurnState? turn = _activeTurn;
        if (turn is not null)
        {
            CompleteActiveTurn(turn, new TurnResult
            {
                SessionId = Id,
                TurnId = turn.TurnId,
                SendKey = turn.SendKey,
                Outcome = TurnOutcome.Interrupted,
                ResponseText = turn.ResponseText.ToString(),
                Usage = new TurnUsage(),
            }, ex);
        }
    }

    private string NextEventId(ulong sourceLine)
    {
        ulong idx = Interlocked.Increment(ref _eventCounter);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Id.Value}:a{_agentEpoch}:L{sourceLine}:{idx}");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private void CancelPendingPermissionEvaluations()
    {
        CancellationTokenSource oldCts;
        lock (_permissionLock)
        {
            oldCts = _permissionEvalCts;
            _permissionEvalCts = new CancellationTokenSource();
        }

        try
        {
            oldCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            oldCts.Dispose();
        }
    }

    private (CancellationTokenSource? TimeoutCts, CancellationTokenSource LinkedCts) CreatePermissionEvalTokens(
        CancellationToken callerCt,
        out bool timeoutExempt)
    {
        timeoutExempt = IsWaitingForHuman();
        CancellationTokenSource? timeoutCts = !timeoutExempt
            && _options.PermissionEvaluationTimeout > TimeSpan.Zero
            && _options.PermissionEvaluationTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(_options.PermissionEvaluationTimeout, _timeProvider)
            : null;

        lock (_permissionLock)
        {
            CancellationTokenSource linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(callerCt, _permissionEvalCts.Token, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(callerCt, _permissionEvalCts.Token);
            return (timeoutCts, linkedCts);
        }
    }

    private sealed class TrackingPermissionPolicy(SessionRuntime owner, IRuntimePermissionCallback inner)
        : IRuntimePermissionCallback
    {
        public async ValueTask<ToolPermissionDecision> EvaluateAsync(
            ToolPermissionRequest request,
            CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref owner._activePermissionCallbacks) == 1)
            {
                Interlocked.Exchange(ref owner._permissionStartedAtUtcTicks, owner._timeProvider.GetUtcNow().UtcTicks);
            }

            (CancellationTokenSource? timeoutCts, CancellationTokenSource linkedCts) =
                owner.CreatePermissionEvalTokens(ct, out bool timeoutExempt);
            try
            {
                return await inner.EvaluateAsync(request, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                string reason = timeoutExempt
                    ? "Permission evaluation cancelled."
                    : "Permission evaluation cancelled or timed out.";
                return new ToolPermissionDecision(Allowed: false, Reason: reason);
            }
            finally
            {
                linkedCts.Dispose();
                timeoutCts?.Dispose();
                if (Interlocked.Decrement(ref owner._activePermissionCallbacks) == 0)
                {
                    Interlocked.Exchange(ref owner._permissionStartedAtUtcTicks, 0);
                }
            }
        }
    }

    private sealed class ActiveTurnState(
        string turnId,
        string sendKey,
        TaskCompletionSource<TurnResult>? completion,
        ChannelWriter<AgentEvent>? streamSink,
        Activity? activity,
        bool checkCacheMissOnResume,
        long startedTimestamp,
        DateTimeOffset startedAtUtc)
    {
        public string TurnId { get; } = turnId;
        public string SendKey { get; } = sendKey;
        public TaskCompletionSource<TurnResult>? Completion { get; } = completion;
        public ChannelWriter<AgentEvent>? StreamSink { get; } = streamSink;
        public Activity? Activity { get; } = activity;
        public bool CheckCacheMissOnResume { get; } = checkCacheMissOnResume;
        public long StartedTimestamp { get; } = startedTimestamp;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public StringBuilder ResponseText { get; } = new();
        public ulong InputTokens { get; set; }
        public ulong OutputTokens { get; set; }
        public ulong CacheReadTokens { get; set; }
        public ulong CacheWriteTokens { get; set; }
        public decimal? EstimatedCostUsd { get; set; }
        public double LastCacheReadRatio { get; set; }
        public bool SawUsage { get; set; }
        public bool CacheMissWarningEmitted { get; set; }
        public bool YieldRequested { get; set; }
        public bool OutputLimitExceeded { get; set; }
        public bool EmittedOutput { get; set; }
        public bool HasAttemptedAccountFailover { get; set; }
        public HashSet<AccountId> ExcludedAccounts { get; } = [];
        public PromptInput? LastPrompt { get; set; }
        public SendOptions? LastSendOptions { get; set; }
    }

    private enum WatchdogReason
    {
        TurnStall = 0,
        TurnTimeout = 1,
        MaxProcessUptime = 2,
        MaxSessionLifetime = 3,
    }

    private abstract record SessionCommand;

    private sealed record SendCommand(
        PromptInput Prompt,
        SendOptions Options,
        TaskCompletionSource<TurnResult> Completion,
        ChannelWriter<AgentEvent>? StreamSink,
        CancellationToken CancellationToken) : SessionCommand;

    private sealed record InboundLineCommand(ulong AgentEpoch, TimestampedLine Line);

    private sealed record CompletedInboundLineCommand(
        ulong AgentEpoch,
        long InFlightId,
        IReadOnlyList<AgentEvent>? Events,
        Exception? Error) : SessionCommand;

    private sealed record ProcessExitedCommand(ulong AgentEpoch, ProcessExitInfo ExitInfo) : SessionCommand;

    private sealed record WatchdogExpiredCommand(ulong AgentEpoch, WatchdogReason Reason, string? TurnId) : SessionCommand;

    private sealed record InterruptCommand(TaskCompletionSource Completion) : SessionCommand;

    private sealed record RegisterYieldCommand(
        string Kind,
        string Title,
        string? PayloadJson,
        IReadOnlyList<InteractionOption> Options,
        TaskCompletionSource<string> Completion) : SessionCommand;

    private sealed record ResolveInteractionCommand(
        InteractionResolution Resolution,
        TaskCompletionSource Completion) : SessionCommand;

    private sealed record ReattachCommand(
        TaskCompletionSource<bool> Completion,
        CancellationToken CancellationToken) : SessionCommand;

    /// <summary>
    /// Attempts to download and safely restore the latest portable session checkpoint from
    /// <see cref="SessionRuntimeOptions.CheckpointStore"/> into <see cref="SessionRuntimeOptions.ConfigDirectory"/>,
    /// remapping <c>&lt;encoded-cwd&gt;</c> path segments for <c>claude</c> and <c>grok</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if a checkpoint was found and restored; otherwise <see langword="false"/>.</returns>
    public async Task<bool> TryRestoreLatestCheckpointAsync(CancellationToken ct = default)
    {
        if (_options.CheckpointStore is not { } checkpointStore)
        {
            return false;
        }

        SessionCheckpointManifest? manifest = await checkpointStore
            .TryGetLatestManifestAsync(Id, ct)
            .ConfigureAwait(false);
        if (manifest is null)
        {
            return false;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-rt-ckpt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string zipPath = Path.Combine(tempDir, "checkpoint.zip");
            FileStream download = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
            await using (download.ConfigureAwait(false))
            {
                await checkpointStore.DownloadAsync(manifest, download, ct).ConfigureAwait(false);
            }

            Directory.CreateDirectory(_options.ConfigDirectory);
            string targetEncodedCwd = EncodeCheckpointWorkingDirectory(_options.WorkingDirectory);
            await ExtractCheckpointZipSafelyAsync(
                zipPath,
                Path.GetFullPath(_options.ConfigDirectory),
                manifest.Provider,
                manifest.SourceEncodedWorkingDirectory,
                targetEncodedCwd,
                ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            TryDeleteCheckpointTempDirectory(tempDir);
        }
    }

    private async Task ExportCheckpointOnSleepAsync()
    {
        if (_options.CheckpointStore is not { } checkpointStore
            || !Directory.Exists(_options.ConfigDirectory))
        {
            return;
        }

        string fullConfigDir = Path.GetFullPath(_options.ConfigDirectory);
        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-rt-ckpt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string zipPath = Path.Combine(tempDir, "checkpoint.zip");
            string effectiveSessionId = CurrentSnapshot.VendorSessionId ?? Id.Value;
            int archivedCount = await BuildCheckpointZipAsync(Provider, fullConfigDir, effectiveSessionId, zipPath, _disposeCts.Token)
                .ConfigureAwait(false);
            if (archivedCount == 0)
            {
                return;
            }

            SessionCheckpointManifest manifest = new()
            {
                SessionId = Id,
                Provider = Provider,
                AgentEpoch = _agentEpoch,
                VendorSessionId = CurrentSnapshot.VendorSessionId,
                SourceEncodedWorkingDirectory = EncodeCheckpointWorkingDirectory(_options.WorkingDirectory),
                ObjectKey = string.Empty,
                Sha256 = string.Empty,
                SizeBytes = 0,
                CreatedAtUtc = _options.TimeProvider.GetUtcNow(),
            };

            FileStream stream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await checkpointStore.SaveAsync(manifest, stream, _disposeCts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteCheckpointTempDirectory(tempDir);
        }
    }

    private async Task TryImportCheckpointForResumeAsync(StartMode mode, string vendorSessionId, CancellationToken ct)
    {
        if (mode != StartMode.Resume || _options.CheckpointStore is null)
        {
            return;
        }

        if (HasLocalCheckpointState(Provider, _options.ConfigDirectory, vendorSessionId))
        {
            return;
        }

        await TryRestoreLatestCheckpointAsync(ct).ConfigureAwait(false);
    }

    private static bool HasLocalCheckpointState(AgentProviderId provider, string configDir, string vendorSessionId)
    {
        if (!Directory.Exists(configDir))
        {
            return false;
        }

        string candidateDir = provider == AgentProviderId.Claude
            ? Path.Combine(configDir, "claude", "projects")
            : provider == AgentProviderId.Grok
                ? Path.Combine(configDir, "grok-home", "sessions")
                : Path.Combine(configDir, "home", ".gemini", "antigravity-cli", "conversations");
        if (!Directory.Exists(candidateDir))
        {
            return false;
        }

        if (provider == AgentProviderId.Antigravity && !string.IsNullOrWhiteSpace(vendorSessionId))
        {
            return File.Exists(Path.Combine(candidateDir, $"{vendorSessionId}.db"));
        }

        return Directory.EnumerateFiles(candidateDir, "*", SearchOption.AllDirectories).Any();
    }

    private static async Task<int> BuildCheckpointZipAsync(
        AgentProviderId provider,
        string fullConfigDir,
        string effectiveSessionId,
        string zipPath,
        CancellationToken ct)
    {
        int count = 0;
        FileStream zipStream = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            using ZipArchive archive = new(zipStream, ZipArchiveMode.Create, leaveOpen: true);
            if (provider == AgentProviderId.Antigravity)
            {
                string dbRel = Path.Combine("home", ".gemini", "antigravity-cli", "conversations", $"{effectiveSessionId}.db");
                string dbFull = Path.Combine(fullConfigDir, dbRel);
                if (File.Exists(dbFull) && !IsCheckpointSymlink(dbFull) && await IsValidSqliteFileAsync(dbFull, ct).ConfigureAwait(false))
                {
                    await AddCheckpointFileAsync(archive, dbFull, dbRel.Replace('\\', '/'), ct).ConfigureAwait(false);
                    count++;
                }

                return count;
            }

            foreach (string filePath in Directory.EnumerateFiles(fullConfigDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                string relativePath = Path.GetRelativePath(fullConfigDir, filePath).Replace('\\', '/');
                if (IsCheckpointSymlink(filePath) || ShouldExcludeFromCheckpoint(relativePath))
                {
                    continue;
                }

                await AddCheckpointFileAsync(archive, filePath, relativePath, ct).ConfigureAwait(false);
                count++;
            }
        }

        return count;
    }

    private static async Task ExtractCheckpointZipSafelyAsync(
        string zipPath,
        string fullTargetDir,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string targetEncodedCwd,
        CancellationToken ct)
    {
        string targetPrefix = fullTargetDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullTargetDir
            : string.Concat(fullTargetDir, Path.DirectorySeparatorChar);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        FileStream zipStream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            using ZipArchive archive = new(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            List<(ZipArchiveEntry Entry, string Remapped)> plan = BuildCheckpointRestorePlan(
                archive,
                fullTargetDir,
                targetPrefix,
                comparison,
                provider,
                sourceEncodedCwd,
                targetEncodedCwd,
                seen);

            foreach ((ZipArchiveEntry entry, string remapped) in plan)
            {
                ct.ThrowIfCancellationRequested();
                await WriteCheckpointEntryAsync(entry, remapped, fullTargetDir, ct).ConfigureAwait(false);
            }
        }
    }

    private static List<(ZipArchiveEntry Entry, string Remapped)> BuildCheckpointRestorePlan(
        ZipArchive archive,
        string fullTargetDir,
        string targetPrefix,
        StringComparison comparison,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string targetEncodedCwd,
        HashSet<string> seen)
    {
        List<(ZipArchiveEntry, string)> plan = new(archive.Entries.Count);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ValidateCheckpointZipEntry(entry);
            string normalized = entry.FullName.Replace('\\', '/');
            if (ShouldExcludeFromCheckpoint(normalized))
            {
                throw new InvalidDataException($"Checkpoint contains disallowed path '{entry.FullName}'.");
            }

            string remapped = RemapCheckpointCwd(normalized, provider, sourceEncodedCwd, targetEncodedCwd);
            if (!seen.Add(remapped.TrimEnd('/')))
            {
                throw new InvalidOperationException($"Checkpoint contains duplicate or case-colliding path '{remapped}'.");
            }

            string resolved = Path.GetFullPath(Path.Combine(fullTargetDir, remapped.Replace('/', Path.DirectorySeparatorChar)));
            if (!resolved.StartsWith(targetPrefix, comparison) && !string.Equals(resolved, fullTargetDir, comparison))
            {
                throw new InvalidDataException($"Checkpoint entry '{entry.FullName}' escapes config directory.");
            }

            plan.Add((entry, remapped));
        }

        return plan;
    }

    private static async Task WriteCheckpointEntryAsync(
        ZipArchiveEntry entry,
        string remapped,
        string fullTargetDir,
        CancellationToken ct)
    {
        string destination = Path.GetFullPath(Path.Combine(fullTargetDir, remapped.Replace('/', Path.DirectorySeparatorChar)));
        if (remapped.EndsWith('/'))
        {
            Directory.CreateDirectory(destination);
            return;
        }

        string? parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        Stream source = await entry.OpenAsync(ct).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            FileStream target = new(destination, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
            await using (target.ConfigureAwait(false))
            {
                await source.CopyToAsync(target, 81920, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task AddCheckpointFileAsync(ZipArchive archive, string filePath, string entryName, CancellationToken ct)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        Stream dest = await entry.OpenAsync(ct).ConfigureAwait(false);
        await using (dest.ConfigureAwait(false))
        {
            FileStream src = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 81920, useAsync: true);
            await using (src.ConfigureAwait(false))
            {
                await src.CopyToAsync(dest, 81920, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> IsValidSqliteFileAsync(string dbPath, CancellationToken ct)
    {
        byte[] magic = "SQLite format 3\0"u8.ToArray();
        byte[] header = new byte[magic.Length];
        FileStream stream = new(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            int read = await stream.ReadAsync(header, ct).ConfigureAwait(false);
            return read == magic.Length && header.AsSpan().SequenceEqual(magic);
        }
    }

    private static void ValidateCheckpointZipEntry(ZipArchiveEntry entry)
    {
        string raw = entry.FullName;
        if (string.IsNullOrEmpty(raw)
            || Path.IsPathRooted(raw)
            || raw.StartsWith('/')
            || raw.StartsWith('\\')
            || (raw.Length >= 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':'))
        {
            throw new InvalidDataException($"Checkpoint entry '{raw}' uses an unsafe path.");
        }

        string[] segments = raw.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Checkpoint entry '{raw}' contains a parent-directory segment.");
            }
        }

        if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
        {
            throw new InvalidDataException($"Checkpoint entry '{raw}' is a symbolic link.");
        }
    }

    private static string RemapCheckpointCwd(
        string normalizedPath,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string targetEncodedCwd)
    {
        if (string.IsNullOrWhiteSpace(sourceEncodedCwd)
            || string.Equals(sourceEncodedCwd, targetEncodedCwd, StringComparison.Ordinal))
        {
            return normalizedPath;
        }

        string? prefix = provider == AgentProviderId.Claude
            ? "claude/projects/"
            : provider == AgentProviderId.Grok
                ? "grok-home/sessions/"
                : null;
        if (prefix is null || !normalizedPath.StartsWith(prefix, StringComparison.Ordinal))
        {
            return normalizedPath;
        }

        string rest = normalizedPath[prefix.Length..];
        string srcPrefix = $"{sourceEncodedCwd}/";
        if (rest.StartsWith(srcPrefix, StringComparison.Ordinal))
        {
            return string.Concat(prefix, targetEncodedCwd, "/", rest[srcPrefix.Length..]);
        }

        return string.Equals(rest, sourceEncodedCwd, StringComparison.Ordinal)
            ? string.Concat(prefix, targetEncodedCwd)
            : normalizedPath;
    }

    private static string EncodeCheckpointWorkingDirectory(string workingDirectory)
    {
        string normalized = Path.GetFullPath(workingDirectory).TrimEnd('/', '\\');
        StringBuilder builder = new(normalized.Length);
        foreach (char ch in normalized)
        {
            bool replace = ch is '/' or '\\' or ':' or '.' || char.IsWhiteSpace(ch);
            builder.Append(replace ? '-' : ch);
        }

        return builder.ToString();
    }

    private static bool ShouldExcludeFromCheckpoint(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (string.Equals(segment, "skill-bin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "logs", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string fileName = segments.Length > 0 ? segments[^1] : normalized;
        return fileName.Contains(".oauth", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith(".credentials", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "auth.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".log.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCheckpointSymlink(string path)
    {
        FileInfo info = new(path);
        return info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    private static void TryDeleteCheckpointTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record SleepCommand(string Reason, TaskCompletionSource Completion) : SessionCommand;

    private sealed record CloseCommand(SessionCloseReason Reason, TaskCompletionSource Completion) : SessionCommand;
}
