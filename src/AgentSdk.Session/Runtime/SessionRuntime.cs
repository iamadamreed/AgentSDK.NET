using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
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
    private static readonly SendOptions DefaultSendOptions = new();

    private readonly SessionRuntimeOptions _options;
    private readonly ActorMailbox _mailbox = new(CommandChannelCapacity);
    private readonly Lock _permissionLock = new();
    private readonly Task _actorLoopTask;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TimeProvider _timeProvider;
    private readonly InMemorySessionStore? _inMemoryStore;
    private readonly SessionWatchdogController _watchdogs;
    private readonly SessionTurnCoordinator _turns;
    private readonly SessionProcessSupervisor _supervisor;
    private readonly string? _sourceVendorSessionId;

    private CancellationTokenSource _permissionEvalCts = new();
    private SessionSnapshot _currentSnapshot;
    private long _nextInFlightInboundId;
    private long _inFlightInboundId;
    private int _activePermissionCallbacks;
    private long _permissionStartedAtUtcTicks;
    private StartMode? _pendingStartMode;
    private bool _hasPriorHistoryForNextTurn;
    private ulong _agentEpoch;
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
        _agentEpoch = _currentSnapshot.AgentEpoch;
        _inMemoryStore = options.Journal as InMemorySessionStore;
        _pendingStartMode = options.InitialStartMode == StartMode.Unspecified ? StartMode.New : options.InitialStartMode;
        _sourceVendorSessionId = options.SourceVendorSessionId;
        _hasPriorHistoryForNextTurn = options.InitialStartMode is StartMode.Resume or StartMode.Fork
            && (options.SourceCompletedTurns > 0 || options.InitialSnapshot.CompletedTurns > 0);

        SessionId sessionId = _currentSnapshot.SessionId;
        AgentProviderId provider = options.Driver.ProviderId;
        TrackingPermissionPolicy permissionCallback = new(this, options.PermissionPolicy);

        _watchdogs = new SessionWatchdogController(
            options,
            provider,
            _timeProvider,
            onIdleFired: () => EnqueueReliableControlCommand(new SleepCommand("idle", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))),
            onWatchdogExpired: (epoch, reason, turnId) => EnqueueReliableControlCommand(new WatchdogExpiredCommand(epoch, reason, turnId)));

        _turns = new SessionTurnCoordinator(
            options,
            sessionId,
            provider,
            _timeProvider,
            _currentSnapshot.LastCumulativeProcessCostUsd);

        _supervisor = new SessionProcessSupervisor(
            options,
            sessionId,
            provider,
            _timeProvider,
            permissionCallback,
            onInboundLine: (epoch, line, ct) => _mailbox.WriteInboundAsync(new InboundLineCommand(epoch, line), ct),
            onProcessExited: (epoch, exit, ct) => _mailbox.WriteControlAsync(new ProcessExitedCommand(epoch, exit), ct),
            cancelPendingPermissionEvaluations: CancelPendingPermissionEvaluations,
            _currentSnapshot.LastProcessedSourceLine,
            options.AccountId ?? _currentSnapshot.AccountId);

        _watchdogs.ArmSessionLifetimeTimer();
        _actorLoopTask = BackgroundTaskRunner.RunDetached(RunActorLoopAsync);
    }

    /// <inheritdoc />
    public SessionId Id => CurrentSnapshot.SessionId;

    /// <inheritdoc />
    public AgentProviderId Provider => _options.Driver.ProviderId;

    /// <inheritdoc />
    public AgentCapabilities Capabilities => _supervisor.Connection?.NegotiatedCapabilities ?? _options.Driver.StaticCapabilities;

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

        SendOptions resolvedOptions = options ?? DefaultSendOptions;
        TaskCompletionSource<TurnResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration cancelReg = RegisterTurnCancellation(tcs, ct);
        await _mailbox.WriteControlAsync(
            new SendCommand(prompt, resolvedOptions, tcs, StreamSink: null, ct),
            ct).ConfigureAwait(false);

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> StreamTurnAsync(
        PromptInput prompt,
        SendOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ThrowIfDisposed();

        SendOptions resolvedOptions = options ?? DefaultSendOptions;
        Channel<AgentEvent> streamChannel = Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(CommandChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        bool turnCompleted = false;
        TaskCompletionSource<TurnResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration cancelReg = RegisterTurnCancellation(tcs, ct);
        try
        {
            await _mailbox.WriteControlAsync(
                new SendCommand(prompt, resolvedOptions, tcs, streamChannel.Writer, ct),
                ct).ConfigureAwait(false);

            await foreach (AgentEvent evt in streamChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return evt;
            }

            _ = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            turnCompleted = true;
        }
        finally
        {
            if (!turnCompleted && !tcs.Task.IsCompleted)
            {
                _mailbox.TryWriteControl(new CancelTurnCommand(tcs));
            }
        }
    }

    private CancellationTokenRegistration RegisterTurnCancellation(
        TaskCompletionSource<TurnResult> targetCompletion,
        CancellationToken ct) =>
        ct.CanBeCanceled
            ? ct.Register(
                static state =>
                {
                    (SessionRuntime self, TaskCompletionSource<TurnResult> target) =
                        ((SessionRuntime, TaskCompletionSource<TurnResult>))state!;
                    self._mailbox.TryWriteControl(new CancelTurnCommand(target));
                },
                (this, targetCompletion))
            : default;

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
        await _mailbox.WriteControlAsync(new InterruptCommand(tcs), ct).ConfigureAwait(false);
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
        await _mailbox.WriteControlAsync(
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
        await _mailbox.WriteControlAsync(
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

        SessionId childId = options?.ChildSessionId ?? new SessionId(SessionTurnCoordinator.NewPrefixedId("sess-"));
        AccountId? stickyAccount = options?.AccountId ?? _supervisor.ActiveAccountId ?? _options.AccountId ?? parent.AccountId;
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

    /// <summary>
    /// Attempts to download and safely restore the latest portable session checkpoint from
    /// <see cref="SessionRuntimeOptions.CheckpointStore"/> into <see cref="SessionRuntimeOptions.ConfigDirectory"/>,
    /// remapping <c>&lt;encoded-cwd&gt;</c> path segments for <c>claude</c> and <c>grok</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if a checkpoint was found and restored; otherwise <see langword="false"/>.</returns>
    public Task<bool> TryRestoreLatestCheckpointAsync(CancellationToken ct = default) =>
        SessionCheckpointArchiver.TryRestoreLatestAsync(
            _options.CheckpointStore,
            Id,
            _options.ConfigDirectory,
            _options.WorkingDirectory,
            ct);

    internal async Task<bool> TryReattachActiveProcessAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mailbox.WriteControlAsync(new ReattachCommand(tcs, ct), ct).ConfigureAwait(false);
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task WarmAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mailbox.WriteControlAsync(new WarmCommand(tcs), ct).ConfigureAwait(false);
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SleepAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _mailbox.WriteControlAsync(new SleepCommand("explicit", tcs), ct).ConfigureAwait(false);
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
        if (_mailbox.TryWriteControl(new CloseCommand(reason, tcs)))
        {
            await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await _mailbox.WriteControlAsync(new CloseCommand(reason, tcs), ct).ConfigureAwait(false);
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
            if (!_mailbox.TryWriteControl(new CloseCommand(SessionCloseReason.Completed, tcs)))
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
            _mailbox.CompleteControl();
            _mailbox.CompleteInbound();
            _watchdogs.DisposeAllTimers();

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

    private async Task RunActorLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                if (_mailbox.TryDequeueControl(out SessionCommand? controlCmd))
                {
                    await DispatchCommandAsync(controlCmd).ConfigureAwait(false);
                    continue;
                }

                bool allowInbound = _inFlightInboundId == 0;
                if (allowInbound && _mailbox.TryDequeueInbound(out InboundLineCommand lineCmd))
                {
                    await HandleInboundLineAsync(lineCmd).ConfigureAwait(false);
                    continue;
                }

                if (!await _mailbox.WaitAsync(allowInbound, _disposeCts.Token).ConfigureAwait(false))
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
            _watchdogs.DisposeAllTimers();
            await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);
            _turns.FailActiveTurn(new OperationCanceledException("Session runtime was disposed."));
        }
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

            case CancelTurnCommand cancelTurn:
                await HandleCancelTurnAsync(cancelTurn).ConfigureAwait(false);
                break;

            case WarmCommand warm:
                await HandleWarmAsync(warm).ConfigureAwait(false);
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

            cmd.CancellationToken.ThrowIfCancellationRequested();

            string sendKey = string.IsNullOrWhiteSpace(cmd.Options.IdempotencyKey)
                ? Guid.NewGuid().ToString("N")
                : cmd.Options.IdempotencyKey;

            if (_turns.TryGetCachedTurnResult(sendKey, out TurnResult? cached) && cached is not null)
            {
                cmd.StreamSink?.TryComplete();
                cmd.Completion.TrySetResult(cached);
                return;
            }

            SessionSnapshot snap = CurrentSnapshot;
            if (snap.AdmittedSendKeys.Contains(sendKey))
            {
                cmd.StreamSink?.TryComplete();
                cmd.Completion.TrySetResult(CreateDedupedTurnResult(sendKey, snap));
                return;
            }

            EnforceBudgets(snap);

            await EnsureProcessAsync(requestedMode: null, cmd.CancellationToken).ConfigureAwait(false);
            cmd.CancellationToken.ThrowIfCancellationRequested();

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

    private TurnResult CreateDedupedTurnResult(string sendKey, SessionSnapshot snap) => new()
    {
        SessionId = Id,
        TurnId = sendKey,
        SendKey = sendKey,
        Outcome = TurnOutcome.Success,
        ResponseText = string.Empty,
        Usage = new TurnUsage(),
        PendingInteractions = snap.PendingInteractions.Count == 0 ? [] : [.. snap.PendingInteractions.Values],
    };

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
        _watchdogs.DisposeIdleTimer();

        if (_turns.ActiveTurn is { } active)
        {
            throw new InvalidOperationException($"Session '{Id}' already has an active turn '{active.TurnId}'.");
        }

        string turnId = SessionTurnCoordinator.NewPrefixedId("turn-");
        bool checkCacheMiss = _hasPriorHistoryForNextTurn;
        _hasPriorHistoryForNextTurn = false;

        _ = _turns.StartTurn(
            turnId,
            sendKey,
            prompt,
            sendOptions,
            completion,
            streamSink,
            checkCacheMiss,
            CurrentSnapshot.AgentSlug);

        _watchdogs.ArmTurnWatchdogs(_agentEpoch, turnId, turnTimeoutOverride ?? _options.DefaultTurnTimeout);

        await EmitTurnStartEventsAsync(prompt, sendKey, verb, senderId, hopCount, ct).ConfigureAwait(false);

        if (_supervisor.Connection is not { } connection)
        {
            throw new InvalidOperationException($"Session '{Id}' failed to open harness connection.");
        }

        await connection.SendPromptAsync(prompt, sendKey, ct).ConfigureAwait(false);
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

        await AppendStateEventAsync(SessionState.RunningTurn, ct: ct).ConfigureAwait(false);
    }

    private async Task HandleInboundLineAsync(InboundLineCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch || _supervisor.Connection is not { } connection)
        {
            return;
        }

        ValueTask<IReadOnlyList<AgentEvent>> eventsTask;
        try
        {
            eventsTask = connection.OnLineAsync(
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

        if (cmd.AgentEpoch != _agentEpoch || _supervisor.Connection is null || _closed)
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
            ? _turns.NormalizeUsageEvent(rawUsage)
            : rawEvent;
        AgentEvent stored = await AppendDurableAsync(eventToPersist, _disposeCts.Token).ConfigureAwait(false);

        switch (stored)
        {
            case TranscriptItemEvent item when _turns.ActiveTurn is { } turn:
                turn.EmittedOutput = true;
                if (item.IsCompleted
                    && string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal)
                    && item.ParentToolUseId is null
                    && !string.IsNullOrEmpty(item.Text)
                    && turn.ResponseText.Length == 0)
                {
                    await AppendTurnResponseTextAsync(turn, item.Text).ConfigureAwait(false);
                }

                break;

            case InteractionRequestedEvent when _turns.ActiveTurn is { } turn:
                turn.EmittedOutput = true;
                break;

            case UsageObservedEvent usage:
                if (_turns.RecordUsageAndShouldWarnCacheMiss(usage))
                {
                    await EmitCacheMissNoticeAsync().ConfigureAwait(false);
                }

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

        if (volatileEvt is ContentDeltaEvent delta && _turns.ActiveTurn is { } turn)
        {
            turn.EmittedOutput = true;
            if (delta.Kind == ContentDeltaKind.Text && delta.ParentToolUseId is null)
            {
                await AppendTurnResponseTextAsync(turn, delta.DeltaText).ConfigureAwait(false);
            }
        }

        PublishVolatile(volatileEvt);
    }

    private async Task EmitCacheMissNoticeAsync()
    {
        if (_turns.ActiveTurn is { } turn)
        {
            turn.CacheMissWarningEmitted = true;
        }

        await EmitNoticeAsync("warning", "cache.miss_on_resume", "Prompt cache miss on resumed/forked turn (CacheReadRatio == 0).")
            .ConfigureAwait(false);
    }

    private Task<AgentEvent> EmitNoticeAsync(string level, string code, string message)
    {
        NoticeEvent notice = new()
        {
            SessionId = Id,
            JournalEpoch = CurrentSnapshot.JournalEpoch,
            WorkerEpoch = CurrentSnapshot.WorkerEpoch,
            AgentEpoch = _agentEpoch,
            EventId = NextEventId(sourceLine: 0),
            Level = level,
            Code = code,
            Message = message,
        };
        return AppendDurableAsync(notice, _disposeCts.Token);
    }

    private void ForwardQuotaObservation(QuotaObservedEvent quota)
    {
        if (_options.AccountPool is not { } pool)
        {
            return;
        }

        // Never trust an unverified provider-reported account identity over the session's active lease.
        QuotaObservedEvent trustedQuota = _supervisor.ActiveAccountId is { } trusted
            ? quota with { AccountId = trusted }
            : quota;
        pool.RecordQuotaObservation(trustedQuota);
    }

    private async Task HandleQuotaRejectedAsync(QuotaObservedEvent quota)
    {
        SessionTurnCoordinator.ActiveTurnState? turn = _turns.ActiveTurn;
        if (turn is not null && await TryPreOutputAccountFailoverAsync(turn).ConfigureAwait(false))
        {
            return;
        }

        TurnResult? quotaResult = null;
        if (turn is not null)
        {
            quotaResult = _turns.BuildTurnResult(turn, TurnOutcome.QuotaLimit, structuredOutputJson: null, CurrentSnapshot.PendingInteractions);
            _watchdogs.DisposeTurnWatchdogs();
            _turns.DetachActiveTurnAndCompleteStream(turn, quotaResult, exception: null);
        }

        try
        {
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);

            await AppendStateEventAsync(
                SessionState.AsleepIdle,
                sleepReason: "quota",
                wakeAtUtc: quota.ResetsAtUtc,
                detail: quota.LimitingWindow is not null
                    ? string.Concat("Quota rejected (", quota.LimitingWindow, ")")
                    : "Quota rejected").ConfigureAwait(false);
        }
        finally
        {
            if (turn is not null && quotaResult is not null)
            {
                SessionTurnCoordinator.SignalTurnCompletion(turn, quotaResult, exception: null);
            }
        }
    }

    private async Task<bool> TryPreOutputAccountFailoverAsync(SessionTurnCoordinator.ActiveTurnState turn)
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
        AccountId? previousAccount = _supervisor.ActiveAccountId;
        if (previousAccount is { } failedAccount)
        {
            turn.AddExcludedAccount(failedAccount);
        }

        _supervisor.ActiveAccountId = null;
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
            _supervisor.AllowAccountSwitchForNextLaunch = true;
        }

        try
        {
            await EnsureProcessAsync(fallbackMode, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (QuotaExceededException)
        {
            _supervisor.AllowAccountSwitchForNextLaunch = false;
            _supervisor.ActiveAccountId = previousAccount;
            return false;
        }

        if (_supervisor.Connection is not { } connection)
        {
            return false;
        }

        await AppendStateEventAsync(SessionState.RunningTurn).ConfigureAwait(false);
        await connection.SendPromptAsync(turn.LastPrompt, turn.SendKey, _disposeCts.Token).ConfigureAwait(false);
        return true;
    }

    private async Task HandleTurnCompletedAsync(TurnEvent turnEvent)
    {
        SessionTurnCoordinator.ActiveTurnState? turn = _turns.ActiveTurn;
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
        if (outcome == TurnOutcome.Success
            && _options.MaxCostPerTurnUsd is { } perTurnCap
            && turn.EstimatedCostUsd is { } turnCost
            && turnCost >= perTurnCap)
        {
            outcome = TurnOutcome.BudgetExceeded;
        }

        _turns.LastTurnOutcome = outcome;
        _turns.RecordTurnOperationDuration(turn, outcome);

        TurnResult result = _turns.BuildTurnResult(
            turn,
            outcome,
            turnEvent.StructuredOutputJson,
            CurrentSnapshot.PendingInteractions,
            turnEvent.DurationMs,
            turnEvent);
        Exception? failure = null;

        _watchdogs.DisposeTurnWatchdogs();
        _turns.DetachActiveTurnAndCompleteStream(turn, result, failure);
        try
        {
            await TransitionAfterTurnAsync(outcome, turnEvent.QuotaResetAtUtc).ConfigureAwait(false);
        }
        finally
        {
            SessionTurnCoordinator.SignalTurnCompletion(turn, result, failure);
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

        if (_supervisor.RecycleProcessAfterTurn)
        {
            _supervisor.RecycleProcessAfterTurn = false;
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

        await AppendStateEventAsync(SessionState.WarmIdle, ct: _disposeCts.Token).ConfigureAwait(false);
        _watchdogs.ArmIdleTimer(_closed, _supervisor.ProcessHandle is not null);
    }

    private Task<AgentEvent> AppendStateEventAsync(
        SessionState state,
        string? sleepReason = null,
        DateTimeOffset? wakeAtUtc = null,
        string? detail = null,
        CancellationToken ct = default)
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
        return AppendDurableAsync(evt, ct == default ? _disposeCts.Token : ct);
    }

    private async Task AppendTurnResponseTextAsync(SessionTurnCoordinator.ActiveTurnState turn, string text)
    {
        if (_turns.TryAppendResponseText(turn, text, out int exceededLimit))
        {
            await EmitNoticeAsync(
                "warning",
                "turn.output_limit_exceeded",
                $"Turn response text exceeded limit ({exceededLimit} characters) and was truncated.").ConfigureAwait(false);
        }
    }

    private async Task HandleProcessExitedAsync(ProcessExitedCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch)
        {
            return;
        }

        bool isFastCrash = _supervisor.IsFastCrash();
        bool excluded = cmd.ExitInfo.Reason is ProcessExitReason.Normal or ProcessExitReason.Signaled
            || _turns.LastTurnOutcome is TurnOutcome.QuotaLimit or TurnOutcome.BudgetExceeded or TurnOutcome.Interrupted or TurnOutcome.Refusal;
        bool succeeded = cmd.ExitInfo.Reason == ProcessExitReason.Normal;
        _supervisor.RecordCircuitOutcome(succeeded, isFastCrash, countsAsFailure: !succeeded && !excluded);
        _supervisor.ReleaseAdmissionSlot();

        IHarnessConnection? conn = _supervisor.Connection;
        await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);

        if (conn is not null)
        {
            IReadOnlyList<AgentEvent> exitEvents = conn.OnProcessExit(cmd.ExitInfo);
            foreach (AgentEvent evt in exitEvents)
            {
                await ProcessHarnessEventAsync(evt).ConfigureAwait(false);
            }
        }

        SessionTurnCoordinator.ActiveTurnState? detachedTurn = _turns.ActiveTurn;
        TurnResult? detachedResult = null;
        if (detachedTurn is not null)
        {
            _turns.LastTurnOutcome = TurnOutcome.ProcessExit;
            detachedResult = _turns.BuildTurnResult(detachedTurn, TurnOutcome.ProcessExit, structuredOutputJson: null, CurrentSnapshot.PendingInteractions);
            _watchdogs.DisposeTurnWatchdogs();
            _turns.DetachActiveTurnAndCompleteStream(detachedTurn, detachedResult, exception: null);
        }

        try
        {
            if (!_closed && CurrentSnapshot.State != SessionState.AsleepIdle && !IsWaitingForHuman())
            {
                string? redactedDetail = string.IsNullOrEmpty(cmd.ExitInfo.StderrTail)
                    ? null
                    : SecretRedactor.Redact(cmd.ExitInfo.StderrTail);
                await AppendStateEventAsync(SessionState.AsleepIdle, sleepReason: "exit", detail: redactedDetail)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (detachedTurn is not null && detachedResult is not null)
            {
                SessionTurnCoordinator.SignalTurnCompletion(detachedTurn, detachedResult, exception: null);
            }
        }
    }

    private async Task HandleInterruptAsync(InterruptCommand cmd)
    {
        try
        {
            CancelPendingPermissionEvaluations();
            if (_supervisor.Connection is { } connection)
            {
                await connection.CancelTurnAsync(_disposeCts.Token).ConfigureAwait(false);
            }

            cmd.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private async Task HandleCancelTurnAsync(CancelTurnCommand cmd)
    {
        if (_turns.ActiveTurn is not { } active || !ReferenceEquals(active.Completion, cmd.TargetCompletion))
        {
            cmd.TargetCompletion.TrySetException(new OperationCanceledException("Turn cancelled by caller."));
            return;
        }

        CancelPendingPermissionEvaluations();
        if (_supervisor.Connection is { } conn)
        {
            try
            {
                await conn.CancelTurnAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _watchdogs.DisposeTurnWatchdogs();
        OperationCanceledException cancelEx = new("Turn cancelled by caller.");
        _turns.DetachActiveTurnAndCompleteStream(active, result: null, exception: cancelEx);
        SessionTurnCoordinator.SignalTurnCompletion(active, result: null, exception: cancelEx);

        await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
        if (!_closed && !_disposeCts.IsCancellationRequested && !IsWaitingForHuman())
        {
            await AppendStateEventAsync(SessionState.AsleepIdle, sleepReason: "cancelled").ConfigureAwait(false);
        }
    }

    private async Task HandleWarmAsync(WarmCommand cmd)
    {
        try
        {
            if (_closed)
            {
                throw new ObjectDisposedException(nameof(SessionRuntime), $"Session '{Id}' is closed.");
            }

            if (_supervisor.HasActiveProcess)
            {
                cmd.Completion.TrySetResult();
                return;
            }

            await EnsureProcessAsync(requestedMode: null, _disposeCts.Token).ConfigureAwait(false);
            if (CurrentSnapshot.State is not (SessionState.WarmIdle or SessionState.RunningTurn))
            {
                await AppendStateEventAsync(SessionState.WarmIdle, ct: _disposeCts.Token).ConfigureAwait(false);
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
            await AppendStateEventAsync(SessionState.WaitingExternal, sleepReason: null, detail: cmd.Title).ConfigureAwait(false);

            if (_turns.ActiveTurn is { } turn)
            {
                turn.YieldRequested = true;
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

            if (_turns.IsInteractionAlreadyResolved(res.InteractionId, CurrentSnapshot.AdmittedSendKeys))
            {
                cmd.Completion.TrySetResult();
                return;
            }

            await ValidatePendingInteractionAsync(res.InteractionId).ConfigureAwait(false);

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
            _turns.TrackResolvedInteraction(res.InteractionId);
            ResumeDeferredWatchdogsIfReady();

            if (_supervisor.Connection is null && !string.IsNullOrEmpty(CurrentSnapshot.VendorSessionId))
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

    private async Task ValidatePendingInteractionAsync(string interactionId)
    {
        if (!CurrentSnapshot.PendingInteractions.TryGetValue(interactionId, out PendingInteraction? pending))
        {
            throw new KeyNotFoundException($"Unknown interaction ID '{interactionId}' for session '{Id}'.");
        }

        if (_options.InteractionAnswerTtl is { } ttl
            && ttl > TimeSpan.Zero
            && pending.RequestedAtUtc != default
            && _timeProvider.GetUtcNow() - pending.RequestedAtUtc > ttl)
        {
            await EmitNoticeAsync("warning", "interaction.expired", $"Interaction '{interactionId}' expired after {ttl}.")
                .ConfigureAwait(false);
            throw new TimeoutException($"Interaction '{interactionId}' expired after {ttl}.");
        }
    }

    private async Task DispatchResolutionPromptAsync(InteractionResolution res)
    {
        string feedback = res.FeedbackJson ?? res.OptionId ?? string.Empty;
        string wakePrompt = string.IsNullOrEmpty(feedback)
            ? string.Concat("[Interaction Resolved: ", res.Outcome, "]")
            : string.Concat("[Interaction Resolved: ", res.Outcome, "] ", feedback);
        string sendKey = string.Concat("resolve:", res.InteractionId);

        if (_turns.ActiveTurn is null)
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
        else if (_supervisor.Connection is { } connection)
        {
            await connection.SendPromptAsync(PromptInput.FromText(wakePrompt), sendKey, _disposeCts.Token)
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

            if (string.Equals(cmd.Reason, "idle", StringComparison.Ordinal) && (_turns.ActiveTurn is not null || IsWaitingForHuman()))
            {
                cmd.Completion.TrySetResult();
                return;
            }

            if (!string.Equals(cmd.Reason, "idle", StringComparison.Ordinal) && _turns.ActiveTurn is not null)
            {
                _watchdogs.DisposeTurnWatchdogs();
                _turns.FailActiveTurn(new OperationCanceledException("Session slept during an active turn."));
            }

            _watchdogs.DisposeIdleTimer();
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
            await SessionCheckpointArchiver.ExportOnSleepAsync(
                _options.CheckpointStore,
                Id,
                Provider,
                _agentEpoch,
                CurrentSnapshot.VendorSessionId,
                _options.ConfigDirectory,
                _options.WorkingDirectory,
                _timeProvider,
                _disposeCts.Token).ConfigureAwait(false);

            await AppendStateEventAsync(SessionState.AsleepIdle, sleepReason: cmd.Reason).ConfigureAwait(false);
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
            _watchdogs.DisposeIdleTimer();
            _watchdogs.DisposeTurnWatchdogs();
            _turns.FailActiveTurn(new OperationCanceledException(string.Concat("Session closed: ", cmd.Reason.ToString())));
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);

            await AppendStateEventAsync(
                SessionState.Closed,
                detail: cmd.Reason.ToString(),
                ct: CancellationToken.None).ConfigureAwait(false);
            cmd.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cmd.Completion.TrySetException(ex);
        }
    }

    private async Task EnsureProcessAsync(StartMode? requestedMode, CancellationToken ct)
    {
        if (_supervisor.HasActiveProcess)
        {
            return;
        }

        _watchdogs.DisposeIdleTimer();
        await _supervisor.AcquireAdmissionSlotAsync(ct).ConfigureAwait(false);
        try
        {
            _supervisor.AcquireCircuitLeases();
        }
        catch
        {
            _supervisor.ReleaseAdmissionSlot();
            throw;
        }

        SessionSnapshot snap = CurrentSnapshot;
        if (snap.ActiveProcess is { } activeProc && snap.AgentEpoch > 0)
        {
            try
            {
                if (await TryReattachAndActivateAsync(snap, activeProc, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch
            {
                _supervisor.RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
                _supervisor.ReleaseAdmissionSlot();
                throw;
            }
        }

        await LaunchNewProcessAsync(snap, requestedMode, ct).ConfigureAwait(false);
    }

    private async Task LaunchNewProcessAsync(
        SessionSnapshot snap,
        StartMode? requestedMode,
        CancellationToken ct)
    {
        (StartMode mode, string vendorSessionId, ulong epoch) = PrepareLaunchParameters(snap, requestedMode);
        AccountAuthMaterial? accountAuth;
        try
        {
            accountAuth = await _supervisor.AcquireAccountAndAuthAsync(
                snap,
                mode,
                _turns.ActiveTurn?.ExcludedAccounts,
                ct).ConfigureAwait(false);
        }
        catch
        {
            _supervisor.RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
            _supervisor.ReleaseAccountLease();
            _supervisor.ReleaseAdmissionSlot();
            throw;
        }

        Directory.CreateDirectory(_options.ConfigDirectory);
        Directory.CreateDirectory(_options.TempDirectory);
        await SessionCheckpointArchiver.TryImportForResumeAsync(
            _options.CheckpointStore,
            Id,
            Provider,
            mode,
            vendorSessionId,
            _options.ConfigDirectory,
            _options.WorkingDirectory,
            ct).ConfigureAwait(false);

        await AppendStateEventAsync(SessionState.Starting, ct: _disposeCts.Token).ConfigureAwait(false);

        HarnessStartSpec spec = _supervisor.BuildHarnessStartSpec(
            snap,
            mode,
            vendorSessionId,
            _sourceVendorSessionId,
            epoch,
            accountAuth);
        _supervisor.RecordLaunchAuthState(spec, accountAuth);
        AgentLaunchPlan plan = _options.Driver.PlanLaunch(spec);

        (IProcessHandle handle, IHarnessConnection connection) = await _supervisor
            .LaunchAndOpenAsync(spec, plan, epoch, _watchdogs.RecordWatchdogKill, ct)
            .ConfigureAwait(false);

        _turns.LastTurnOutcome = null;
        ProcessIdentity identity = SessionProcessSupervisor.GetHandleIdentity(handle);
        await AppendProcessEventAsync("spawned", handle.ProcessId, connection.VendorSessionId, epoch, ct, identity).ConfigureAwait(false);
        await AppendProcessEventAsync("ready", handle.ProcessId, connection.VendorSessionId, epoch, ct, identity).ConfigureAwait(false);
        _supervisor.ConfirmAccountLeaseStarted();

        _supervisor.StartProcessPumps(handle, epoch, afterLine: 0);
        _watchdogs.ArmProcessUptimeTimer(epoch);
        await AppendStateEventAsync(SessionState.WarmIdle, ct: _disposeCts.Token).ConfigureAwait(false);
        _watchdogs.ArmIdleTimer(_closed, hasProcess: true);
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
        _turns.ResetCumulativeProcessCost();
        return (mode, vendorSessionId, _agentEpoch);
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

            if (_supervisor.HasActiveProcess)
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

            _watchdogs.DisposeIdleTimer();
            await _supervisor.AcquireAdmissionSlotAsync(cmd.CancellationToken).ConfigureAwait(false);
            try
            {
                _supervisor.AcquireCircuitLeases();
            }
            catch
            {
                _supervisor.ReleaseAdmissionSlot();
                cmd.Completion.TrySetResult(false);
                return;
            }

            bool reattached = await TryReattachAndActivateAsync(snap, activeProc, cmd.CancellationToken)
                .ConfigureAwait(false);
            if (!reattached)
            {
                _supervisor.RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
                _supervisor.ReleaseAdmissionSlot();
            }

            cmd.Completion.TrySetResult(reattached);
        }
        catch (OperationCanceledException ex) when (cmd.CancellationToken.IsCancellationRequested)
        {
            _supervisor.RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
            _supervisor.ReleaseAdmissionSlot();
            cmd.Completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception)
        {
            _supervisor.RecordCircuitOutcome(succeeded: false, isFastCrash: false, countsAsFailure: false);
            _supervisor.ReleaseAdmissionSlot();
            cmd.Completion.TrySetResult(false);
        }
    }

    private async Task<bool> TryReattachAndActivateAsync(
        SessionSnapshot snap,
        ProcessIdentity activeProc,
        CancellationToken ct)
    {
        (IProcessHandle Handle, IHarnessConnection Connection, ulong AfterLine)? reattached = await _supervisor
            .TryReattachAsync(
                snap,
                activeProc,
                _sourceVendorSessionId,
                () => CloseProcessAsync(emitExitEvent: false),
                ct)
            .ConfigureAwait(false);

        if (reattached is not { } info)
        {
            return false;
        }

        _turns.LastTurnOutcome = null;
        await AppendProcessEventAsync(
            "reattached",
            info.Handle.ProcessId,
            info.Connection.VendorSessionId,
            snap.AgentEpoch,
            ct,
            SessionProcessSupervisor.GetHandleIdentity(info.Handle)).ConfigureAwait(false);
        _supervisor.ConfirmAccountLeaseStarted();

        _supervisor.StartProcessPumps(info.Handle, snap.AgentEpoch, info.AfterLine);
        _watchdogs.ArmProcessUptimeTimer(snap.AgentEpoch);
        EmitFlowControlEvent("replay_complete", $"Reattached at line {info.AfterLine}.");
        await AppendStateEventAsync(SessionState.WarmIdle, ct: _disposeCts.Token).ConfigureAwait(false);
        _watchdogs.ArmIdleTimer(_closed, hasProcess: true);
        return true;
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

    private async Task CloseProcessAsync(bool emitExitEvent)
    {
        _watchdogs.DisposeProcessUptimeTimer();
        _inFlightInboundId = 0;

        (_, int? exitedProcessId) = await _supervisor.DetachAndCloseAsync().ConfigureAwait(false);

        if (emitExitEvent && exitedProcessId is { } processId)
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
    }

    private async Task<AgentEvent> AppendDurableAsync(AgentEvent rawEvent, CancellationToken ct)
    {
        SessionSnapshot current = CurrentSnapshot;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string journalEpoch = ResolveJournalEpoch(current.JournalEpoch);
        ulong workerEpoch = EffectiveWorkerEpoch(current.WorkerEpoch, rawEvent.WorkerEpoch);
        ulong agentEpoch = rawEvent.AgentEpoch == 0 ? _agentEpoch : rawEvent.AgentEpoch;
        DateTimeOffset publishedAt = rawEvent.PublishedAtUtc == default ? now : rawEvent.PublishedAtUtc;
        DateTimeOffset sourceTs = rawEvent.SourceTimestampUtc == default ? now : rawEvent.SourceTimestampUtc;
        string eventId = string.IsNullOrEmpty(rawEvent.EventId) ? NextEventId(rawEvent.SourceLine) : rawEvent.EventId;

        bool alreadyNormalized = rawEvent.SessionId == Id
            && string.Equals(rawEvent.JournalEpoch, journalEpoch, StringComparison.Ordinal)
            && rawEvent.WorkerEpoch == workerEpoch
            && rawEvent.AgentEpoch == agentEpoch
            && rawEvent.PublishedAtUtc == publishedAt
            && rawEvent.SourceTimestampUtc == sourceTs
            && string.Equals(rawEvent.EventId, eventId, StringComparison.Ordinal);

        AgentEvent normalized = alreadyNormalized
            ? rawEvent
            : rawEvent with
            {
                SessionId = Id,
                JournalEpoch = journalEpoch,
                WorkerEpoch = workerEpoch,
                AgentEpoch = agentEpoch,
                PublishedAtUtc = publishedAt,
                SourceTimestampUtc = sourceTs,
                EventId = eventId,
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

        _turns.ActiveTurn?.StreamSink?.TryWrite(stored);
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
        if (_turns.ActiveTurn?.StreamSink is { } sink && !sink.TryWrite(volatileEvent))
        {
            string kind = volatileEvent is FlowControlEvent fc ? fc.Kind : "content_delta";
            AgentSdkDiagnostics.FlowControlDrops.Add(
                1,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.FlowControlKindTag, kind));
        }
    }

    private async Task HandleWatchdogExpiredAsync(WatchdogExpiredCommand cmd)
    {
        if (_closed)
        {
            return;
        }

        switch (cmd.Reason)
        {
            case SessionWatchdogController.WatchdogReason.TurnStall:
                await HandleTurnStallCheckAsync(cmd).ConfigureAwait(false);
                break;

            case SessionWatchdogController.WatchdogReason.TurnTimeout when cmd.AgentEpoch == _agentEpoch
                && _turns.ActiveTurn is { } timedOutTurn
                && string.Equals(timedOutTurn.TurnId, cmd.TurnId, StringComparison.Ordinal):
                await HandleTurnTimeoutAsync(timedOutTurn).ConfigureAwait(false);
                break;

            case SessionWatchdogController.WatchdogReason.MaxProcessUptime when cmd.AgentEpoch == _agentEpoch && _supervisor.ProcessHandle is not null:
                await HandleMaxProcessUptimeAsync().ConfigureAwait(false);
                break;

            case SessionWatchdogController.WatchdogReason.MaxSessionLifetime:
                await HandleMaxSessionLifetimeAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleTurnTimeoutAsync(SessionTurnCoordinator.ActiveTurnState timedOutTurn)
    {
        if (IsWaitingForHuman())
        {
            _watchdogs.DeferTurnTimeout();
            EmitFlowControlEvent("heartbeat", "Turn timeout deferred while waiting for external interaction.");
            return;
        }

        await EscalateWatchdogKillAsync("turn_timeout", $"Turn '{timedOutTurn.TurnId}' exceeded wall-clock timeout.").ConfigureAwait(false);
    }

    private async Task HandleMaxProcessUptimeAsync()
    {
        _watchdogs.RecordWatchdogKill("max_process_uptime");
        if (_turns.ActiveTurn is not null)
        {
            _supervisor.RecycleProcessAfterTurn = true;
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
            _watchdogs.DeferSessionLifetime();
            EmitFlowControlEvent("heartbeat", "Session lifetime deferred while waiting for external interaction.");
            return;
        }

        _watchdogs.RecordWatchdogKill("max_session_lifetime");
        _closed = true;
        _watchdogs.DisposeAllTimers();
        _turns.FailActiveTurn(new TimeoutException("Session reached maximum lifetime."));
        await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);
        await AppendStateEventAsync(SessionState.Closed, sleepReason: null, detail: "max_session_lifetime").ConfigureAwait(false);
    }

    private void ResumeDeferredWatchdogsIfReady()
    {
        if (IsWaitingForHuman() || _closed)
        {
            return;
        }

        if (_watchdogs.TryConsumeDeferredSessionLifetime())
        {
            _watchdogs.ArmSessionLifetimeTimer();
        }

        if (_turns.ActiveTurn is { } turn && _watchdogs.TryConsumeDeferredTurnWatchdogs())
        {
            TimeSpan turnTimeout = turn.LastSendOptions?.Timeout ?? _options.DefaultTurnTimeout;
            _watchdogs.ArmTurnWatchdogs(_agentEpoch, turn.TurnId, turnTimeout);
        }
    }

    private async Task HandleTurnStallCheckAsync(WatchdogExpiredCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch
            || _turns.ActiveTurn is not { } turn
            || !string.Equals(turn.TurnId, cmd.TurnId, StringComparison.Ordinal))
        {
            return;
        }

        if (IsWaitingForHuman())
        {
            _watchdogs.DeferStallCheck();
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
                _watchdogs.RearmStallTimer(cmd.AgentEpoch, turn.TurnId, _options.PermissionEvaluationTimeout - permElapsed);
                return;
            }

            await EscalateWatchdogKillAsync("permission_timeout", $"Permission callback timed out during turn '{turn.TurnId}'.").ConfigureAwait(false);
            return;
        }

        DateTimeOffset lastActivity = _supervisor.ProcessHandle?.LastIoActivityUtc ?? turn.StartedAtUtc;
        TimeSpan idleElapsed = now - lastActivity;
        if (idleElapsed < _options.TurnStallTimeout)
        {
            _watchdogs.RearmStallTimer(cmd.AgentEpoch, turn.TurnId, _options.TurnStallTimeout - idleElapsed);
            return;
        }

        await EscalateWatchdogKillAsync("turn_stall", $"Turn '{turn.TurnId}' stalled without I/O activity for {idleElapsed}.").ConfigureAwait(false);
    }

    private async Task EscalateWatchdogKillAsync(string reasonTag, string message)
    {
        _watchdogs.RecordWatchdogKill(reasonTag);
        await EmitNoticeAsync("warning", $"watchdog.{reasonTag}", SecretRedactor.Redact(message)).ConfigureAwait(false);

        _supervisor.RecordCircuitOutcome(succeeded: false, isFastCrash: _supervisor.IsFastCrash(), countsAsFailure: true);

        await _watchdogs.TerminateWithEscalationAsync(_supervisor.Connection, _supervisor.ProcessHandle, _disposeCts.Token)
            .ConfigureAwait(false);
        await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);

        SessionTurnCoordinator.ActiveTurnState? detachedTurn = _turns.ActiveTurn;
        TurnResult? detachedResult = null;
        TimeoutException? timeoutEx = null;
        if (detachedTurn is not null)
        {
            _turns.LastTurnOutcome = TurnOutcome.Error;
            _turns.RecordTurnOperationDuration(detachedTurn, TurnOutcome.Error);
            detachedResult = _turns.BuildTurnResult(detachedTurn, TurnOutcome.Error, structuredOutputJson: null, CurrentSnapshot.PendingInteractions);
            timeoutEx = new TimeoutException(message);
            _watchdogs.DisposeTurnWatchdogs();
            _turns.DetachActiveTurnAndCompleteStream(detachedTurn, detachedResult, timeoutEx);
        }

        try
        {
            if (!_closed && CurrentSnapshot.State != SessionState.AsleepIdle && !IsWaitingForHuman())
            {
                await AppendStateEventAsync(
                    SessionState.AsleepIdle,
                    sleepReason: reasonTag,
                    detail: SecretRedactor.Redact(message)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (detachedTurn is not null && detachedResult is not null)
            {
                SessionTurnCoordinator.SignalTurnCompletion(detachedTurn, detachedResult, timeoutEx);
            }
        }
    }

    private void EnqueueReliableControlCommand(SessionCommand command)
    {
        if (_mailbox.TryWriteControl(command))
        {
            return;
        }

        _ = WriteControlCommandFallbackAsync(command);
    }

    private async Task WriteControlCommandFallbackAsync(SessionCommand command)
    {
        try
        {
            await _mailbox.WriteControlAsync(command, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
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

    private sealed class ActorMailbox : IValueTaskSource<bool>
    {
        private readonly int _capacity;
        private readonly Lock _gate = new();
        private readonly Queue<SessionCommand> _controlQueue = new();
        private readonly Queue<InboundLineCommand> _inboundQueue = new();
        private readonly Queue<TaskCompletionSource> _controlWriters = new();
        private readonly Queue<TaskCompletionSource> _inboundWriters = new();
        private ManualResetValueTaskSourceCore<bool> _waiter;
        private bool _waiting;
        private bool _waitingAllowInbound;
        private bool _controlCompleted;
        private bool _inboundCompleted;
        private CancellationTokenRegistration _cancelReg;

        public ActorMailbox(int capacity)
        {
            _capacity = capacity;
            _waiter.RunContinuationsAsynchronously = true;
        }

        public bool TryWriteControl(SessionCommand command)
        {
            bool wake = false;
            lock (_gate)
            {
                if (_controlCompleted || _controlQueue.Count >= _capacity)
                {
                    return false;
                }

                _controlQueue.Enqueue(command);
                if (_waiting)
                {
                    _waiting = false;
                    wake = true;
                }
            }

            if (wake)
            {
                _waiter.SetResult(true);
            }

            return true;
        }

        public async ValueTask WriteControlAsync(SessionCommand command, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TaskCompletionSource? spaceWaiter = null;
                bool wake = false;

                lock (_gate)
                {
                    if (_controlCompleted)
                    {
                        throw new ChannelClosedException();
                    }

                    if (_controlQueue.Count < _capacity)
                    {
                        _controlQueue.Enqueue(command);
                        if (_waiting)
                        {
                            _waiting = false;
                            wake = true;
                        }
                    }
                    else
                    {
                        spaceWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _controlWriters.Enqueue(spaceWaiter);
                    }
                }

                if (spaceWaiter is null)
                {
                    if (wake)
                    {
                        _waiter.SetResult(true);
                    }

                    return;
                }

                try
                {
                    await spaceWaiter.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    SignalNextWriterIfSpace(isControl: true);
                    throw;
                }
            }
        }

        public async ValueTask WriteInboundAsync(InboundLineCommand command, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TaskCompletionSource? spaceWaiter = null;
                bool wake = false;

                lock (_gate)
                {
                    if (_inboundCompleted)
                    {
                        throw new ChannelClosedException();
                    }

                    if (_inboundQueue.Count < _capacity)
                    {
                        _inboundQueue.Enqueue(command);
                        if (_waiting && _waitingAllowInbound)
                        {
                            _waiting = false;
                            wake = true;
                        }
                    }
                    else
                    {
                        spaceWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _inboundWriters.Enqueue(spaceWaiter);
                    }
                }

                if (spaceWaiter is null)
                {
                    if (wake)
                    {
                        _waiter.SetResult(true);
                    }

                    return;
                }

                try
                {
                    await spaceWaiter.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    SignalNextWriterIfSpace(isControl: false);
                    throw;
                }
            }
        }

        public bool TryDequeueControl([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SessionCommand? command)
        {
            TaskCompletionSource? writerToWake = null;
            bool ok;
            lock (_gate)
            {
                ok = _controlQueue.TryDequeue(out command);
                if (ok && _controlWriters.Count > 0)
                {
                    writerToWake = _controlWriters.Dequeue();
                }
            }

            writerToWake?.TrySetResult();
            return ok;
        }

        public bool TryDequeueInbound(out InboundLineCommand command)
        {
            TaskCompletionSource? writerToWake = null;
            bool ok;
            lock (_gate)
            {
                ok = _inboundQueue.TryDequeue(out command);
                if (ok && _inboundWriters.Count > 0)
                {
                    writerToWake = _inboundWriters.Dequeue();
                }
            }

            writerToWake?.TrySetResult();
            return ok;
        }

        public void CompleteControl()
        {
            List<TaskCompletionSource>? writers = null;
            bool wakeFalse = false;
            lock (_gate)
            {
                _controlCompleted = true;
                if (_controlWriters.Count > 0)
                {
                    writers = new List<TaskCompletionSource>(_controlWriters.Count);
                    while (_controlWriters.TryDequeue(out TaskCompletionSource? w))
                    {
                        writers.Add(w);
                    }
                }

                if (_waiting && _controlQueue.Count == 0 && (!_waitingAllowInbound || (_inboundCompleted && _inboundQueue.Count == 0)))
                {
                    _waiting = false;
                    wakeFalse = true;
                }
            }

            if (writers is not null)
            {
                ChannelClosedException closed = new();
                foreach (TaskCompletionSource w in writers)
                {
                    w.TrySetException(closed);
                }
            }

            if (wakeFalse)
            {
                _waiter.SetResult(false);
            }
        }

        public void CompleteInbound()
        {
            List<TaskCompletionSource>? writers = null;
            bool wakeFalse = false;
            lock (_gate)
            {
                _inboundCompleted = true;
                if (_inboundWriters.Count > 0)
                {
                    writers = new List<TaskCompletionSource>(_inboundWriters.Count);
                    while (_inboundWriters.TryDequeue(out TaskCompletionSource? w))
                    {
                        writers.Add(w);
                    }
                }

                if (_waiting && _controlCompleted && _controlQueue.Count == 0 && _inboundQueue.Count == 0)
                {
                    _waiting = false;
                    wakeFalse = true;
                }
            }

            if (writers is not null)
            {
                ChannelClosedException closed = new();
                foreach (TaskCompletionSource w in writers)
                {
                    w.TrySetException(closed);
                }
            }

            if (wakeFalse)
            {
                _waiter.SetResult(false);
            }
        }

        public ValueTask<bool> WaitAsync(bool allowInbound, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(ct);
            }

            DisposeCancelRegistration();
            if (!TryPrepareWait(allowInbound, out bool immediateResult, out short token))
            {
                return new ValueTask<bool>(immediateResult);
            }

            CancellationTokenRegistration reg = ct.CanBeCanceled
                ? ct.UnsafeRegister(static (state, tokenArg) => ((ActorMailbox)state!).CancelWaiter(tokenArg), this)
                : default;

            if (TryCommitWait(allowInbound, reg, ct, out bool ready, out bool canceled))
            {
                return new ValueTask<bool>(this, token);
            }

#pragma warning disable VSTHRD103 // CancelWaiter only locks _gate and completes _waiter asynchronously.
            reg.Dispose();
#pragma warning restore VSTHRD103
            return canceled ? ValueTask.FromCanceled<bool>(ct) : new ValueTask<bool>(ready);
        }

        private bool TryPrepareWait(bool allowInbound, out bool immediateResult, out short token)
        {
            lock (_gate)
            {
                if (_controlQueue.Count > 0 || (allowInbound && _inboundQueue.Count > 0))
                {
                    immediateResult = true;
                    token = 0;
                    return false;
                }

                if (_controlCompleted && (!allowInbound || (_inboundCompleted && _inboundQueue.Count == 0)))
                {
                    immediateResult = false;
                    token = 0;
                    return false;
                }

                _waiter.Reset();
                immediateResult = false;
                token = _waiter.Version;
                return true;
            }
        }

        private bool TryCommitWait(
            bool allowInbound,
            CancellationTokenRegistration reg,
            CancellationToken ct,
            out bool ready,
            out bool canceled)
        {
            lock (_gate)
            {
                if (_controlQueue.Count > 0 || (allowInbound && _inboundQueue.Count > 0))
                {
                    ready = true;
                    canceled = false;
                    return false;
                }

                if (_controlCompleted && (!allowInbound || (_inboundCompleted && _inboundQueue.Count == 0)))
                {
                    ready = false;
                    canceled = false;
                    return false;
                }

                if (ct.IsCancellationRequested)
                {
                    ready = false;
                    canceled = true;
                    return false;
                }

                _cancelReg = reg;
                _waiting = true;
                _waitingAllowInbound = allowInbound;
                ready = false;
                canceled = false;
                return true;
            }
        }

        private void DisposeCancelRegistration()
        {
#pragma warning disable VSTHRD103 // CancelWaiter only locks _gate and completes _waiter asynchronously.
            _cancelReg.Dispose();
#pragma warning restore VSTHRD103
            _cancelReg = default;
        }

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            DisposeCancelRegistration();
            return _waiter.GetResult(token);
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _waiter.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _waiter.OnCompleted(continuation, state, token, flags);

        private void CancelWaiter(CancellationToken ct)
        {
            bool cancel = false;
            lock (_gate)
            {
                if (_waiting)
                {
                    _waiting = false;
                    cancel = true;
                }
            }

            if (cancel)
            {
                _waiter.SetException(new OperationCanceledException(ct));
            }
        }

        private void SignalNextWriterIfSpace(bool isControl)
        {
            TaskCompletionSource? next = null;
            lock (_gate)
            {
                if (isControl)
                {
                    if (_controlQueue.Count < _capacity && _controlWriters.Count > 0)
                    {
                        next = _controlWriters.Dequeue();
                    }
                }
                else
                {
                    if (_inboundQueue.Count < _capacity && _inboundWriters.Count > 0)
                    {
                        next = _inboundWriters.Dequeue();
                    }
                }
            }

            next?.TrySetResult();
        }
    }

    private abstract record SessionCommand;

    private sealed record SendCommand(
        PromptInput Prompt,
        SendOptions Options,
        TaskCompletionSource<TurnResult> Completion,
        ChannelWriter<AgentEvent>? StreamSink,
        CancellationToken CancellationToken) : SessionCommand;

    private readonly record struct InboundLineCommand(ulong AgentEpoch, TimestampedLine Line);

    private sealed record CompletedInboundLineCommand(
        ulong AgentEpoch,
        long InFlightId,
        IReadOnlyList<AgentEvent>? Events,
        Exception? Error) : SessionCommand;

    private sealed record ProcessExitedCommand(ulong AgentEpoch, ProcessExitInfo ExitInfo) : SessionCommand;

    private sealed record WatchdogExpiredCommand(ulong AgentEpoch, SessionWatchdogController.WatchdogReason Reason, string? TurnId) : SessionCommand;

    private sealed record InterruptCommand(TaskCompletionSource Completion) : SessionCommand;

    private sealed record CancelTurnCommand(TaskCompletionSource<TurnResult> TargetCompletion) : SessionCommand;

    private sealed record WarmCommand(TaskCompletionSource Completion) : SessionCommand;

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

    private sealed record SleepCommand(string Reason, TaskCompletionSource Completion) : SessionCommand;

    private sealed record CloseCommand(SessionCloseReason Reason, TaskCompletionSource Completion) : SessionCommand;
}
