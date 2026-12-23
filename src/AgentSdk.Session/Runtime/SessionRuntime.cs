using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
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

    private readonly SessionRuntimeOptions _options;
    private readonly Channel<SessionCommand> _commands;
    private readonly ConcurrentDictionary<string, TurnResult> _cachedTurnResults = new(StringComparer.Ordinal);
    private readonly Task _actorLoopTask;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TimeProvider _timeProvider;
    private readonly InMemorySessionStore? _inMemoryStore;

    private SessionSnapshot _currentSnapshot;
    private IProcessHandle? _processHandle;
    private IHarnessConnection? _connection;
    private CancellationTokenSource? _processPumpCts;
    private Task? _linePumpTask;
    private Task? _exitWatchTask;
    private ITimer? _idleTimer;
    private ActiveTurnState? _activeTurn;
    private StartMode? _pendingStartMode;
    private string? _sourceVendorSessionId;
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
        _currentSnapshot = options.InitialSnapshot;
        _agentEpoch = options.InitialSnapshot.AgentEpoch;
        _inMemoryStore = options.Journal as InMemorySessionStore;
        _pendingStartMode = options.InitialStartMode == StartMode.Unspecified ? StartMode.New : options.InitialStartMode;
        _sourceVendorSessionId = options.SourceVendorSessionId;
        _hasPriorHistoryForNextTurn = options.InitialStartMode is StartMode.Resume or StartMode.Fork
            && (options.SourceCompletedTurns > 0 || options.InitialSnapshot.CompletedTurns > 0);

        _commands = Channel.CreateBounded<SessionCommand>(new BoundedChannelOptions(CommandChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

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
        await _commands.Writer.WriteAsync(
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
        await _commands.Writer.WriteAsync(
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
        await _commands.Writer.WriteAsync(new InterruptCommand(tcs), ct).ConfigureAwait(false);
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
        await _commands.Writer.WriteAsync(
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
        await _commands.Writer.WriteAsync(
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
        AccountId? stickyAccount = options?.AccountId ?? _options.AccountId ?? parent.AccountId;
        string childWorkingDir = options?.WorkingDirectory ?? _options.WorkingDirectory;
        string stateRoot = _options.SessionStateRootDirectory ?? Path.GetDirectoryName(_options.ConfigDirectory) ?? Path.GetTempPath();
        string childConfigDir = Path.Combine(stateRoot, childId.Value, "config");
        string childTempDir = Path.Combine(stateRoot, childId.Value, "tmp");

        SessionSnapshot childSnapshot = new()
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

    /// <inheritdoc />
    public async Task SleepAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new SleepCommand("explicit", tcs), ct).ConfigureAwait(false);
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
        if (_commands.Writer.TryWrite(new CloseCommand(reason, tcs)))
        {
            await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await _commands.Writer.WriteAsync(new CloseCommand(reason, tcs), ct).ConfigureAwait(false);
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
            if (!_commands.Writer.TryWrite(new CloseCommand(SessionCloseReason.Completed, tcs)))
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
            _commands.Writer.TryComplete();
            DisposeIdleTimer();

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

            _disposeCts.Dispose();
        }
    }

    private async Task RunActorLoopAsync()
    {
        try
        {
            await foreach (SessionCommand command in _commands.Reader.ReadAllAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                await DispatchCommandAsync(command).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            DisposeIdleTimer();
            await CloseProcessAsync(emitExitEvent: false).ConfigureAwait(false);
            FailActiveTurn(new OperationCanceledException("Session runtime was disposed."));
        }
    }

    private async Task DispatchCommandAsync(SessionCommand command)
    {
        switch (command)
        {
            case SendCommand send:
                await HandleSendAsync(send).ConfigureAwait(false);
                break;

            case InboundLineCommand line:
                await HandleInboundLineAsync(line).ConfigureAwait(false);
                break;

            case ProcessExitedCommand exited:
                await HandleProcessExitedAsync(exited).ConfigureAwait(false);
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
            if (_cachedTurnResults.TryGetValue(sendKey, out TurnResult? cached))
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
            _timeProvider.GetTimestamp());
        _activeTurn = turnState;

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

        IReadOnlyList<AgentEvent> events = await _connection.OnLineAsync(
            cmd.Line.LineNumber,
            cmd.Line.Payload,
            cmd.Line.ReadAtUtc,
            _disposeCts.Token).ConfigureAwait(false);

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
            AgentEvent volatileEvt = rawEvent with
            {
                Sequence = 0,
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                AgentEpoch = _agentEpoch,
                PublishedAtUtc = _timeProvider.GetUtcNow(),
            };

            if (volatileEvt is ContentDeltaEvent delta && _activeTurn is not null)
            {
                _activeTurn.ResponseText.Append(delta.DeltaText);
            }

            PublishVolatile(volatileEvt);
            return;
        }

        AgentEvent stored = await AppendDurableAsync(rawEvent, _disposeCts.Token).ConfigureAwait(false);

        switch (stored)
        {
            case TranscriptItemEvent item when _activeTurn is not null
                && item.IsCompleted
                && string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(item.Text):
                if (_activeTurn.ResponseText.Length == 0)
                {
                    _activeTurn.ResponseText.Append(item.Text);
                }

                break;

            case UsageObservedEvent usage:
                await HandleUsageObservedAsync(usage).ConfigureAwait(false);
                break;

            case QuotaObservedEvent quota when string.Equals(quota.Status, "rejected", StringComparison.OrdinalIgnoreCase):
                await HandleQuotaRejectedAsync(quota).ConfigureAwait(false);
                break;

            case TurnEvent turn when turn.IsCompleted:
                await HandleTurnCompletedAsync(turn).ConfigureAwait(false);
                break;
        }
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

    private async Task HandleQuotaRejectedAsync(QuotaObservedEvent quota)
    {
        ActiveTurnState? turn = _activeTurn;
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
        double elapsedSeconds = _timeProvider.GetElapsedTime(turn.StartedTimestamp).TotalSeconds;
        AgentSdkDiagnostics.OperationDuration.Record(
            elapsedSeconds,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, Provider.Value),
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.OperationNameTag, "invoke_agent"));

        TurnResult result = BuildTurnResult(turn, outcome, turnEvent.StructuredOutputJson, turnEvent.DurationMs);
        Exception? failure = outcome == TurnOutcome.BudgetExceeded
            ? new BudgetExceededException(CurrentSnapshot.TotalSpentUsd, _options.MaxCostUsd ?? 0m)
            : null;

        CompleteActiveTurn(turn, result, failure);
        await TransitionAfterTurnAsync(outcome, turnEvent.QuotaResetAtUtc).ConfigureAwait(false);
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
        turn.Activity?.Dispose();

        if (exception is null)
        {
            _cachedTurnResults[turn.SendKey] = result;
            turn.StreamSink?.TryComplete();
            turn.Completion?.TrySetResult(result);
        }
        else
        {
            turn.StreamSink?.TryComplete(exception);
            turn.Completion?.TrySetException(exception);
        }
    }

    private async Task HandleProcessExitedAsync(ProcessExitedCommand cmd)
    {
        if (cmd.AgentEpoch != _agentEpoch)
        {
            return;
        }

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
            TurnResult exitResult = BuildTurnResult(_activeTurn, TurnOutcome.ProcessExit, structuredOutputJson: null);
            CompleteActiveTurn(_activeTurn, exitResult, exception: null);
        }

        if (!_closed && CurrentSnapshot.State != SessionState.AsleepIdle)
        {
            SessionStateChangedEvent asleep = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                State = SessionState.AsleepIdle,
                SleepReason = "exit",
                Detail = cmd.ExitInfo.StderrTail,
            };
            await AppendDurableAsync(asleep, _disposeCts.Token).ConfigureAwait(false);
        }
    }

    private async Task HandleInterruptAsync(InterruptCommand cmd)
    {
        try
        {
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
            InteractionResolvedEvent resolved = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                InteractionId = res.InteractionId,
                Outcome = res.Outcome,
                OptionId = res.OptionId,
                ResolvedBy = res.ResolvedBy,
                FeedbackJson = res.FeedbackJson,
            };
            await AppendDurableAsync(resolved, _disposeCts.Token).ConfigureAwait(false);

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

            // Do not interrupt an actively running turn on automatic idle timeout.
            if (string.Equals(cmd.Reason, "idle", StringComparison.Ordinal) && _activeTurn is not null)
            {
                cmd.Completion.TrySetResult();
                return;
            }

            DisposeIdleTimer();
            await CloseProcessAsync(emitExitEvent: true).ConfigureAwait(false);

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

        SessionSnapshot snap = CurrentSnapshot;
        (StartMode mode, string vendorSessionId, ulong epoch) = PrepareLaunchParameters(snap, requestedMode);

        Directory.CreateDirectory(_options.ConfigDirectory);
        Directory.CreateDirectory(_options.TempDirectory);

        await AppendStateEventAsync(SessionState.Starting).ConfigureAwait(false);

        HarnessStartSpec spec = BuildHarnessStartSpec(snap, mode, vendorSessionId, epoch);
        AgentLaunchPlan plan = _options.Driver.PlanLaunch(spec);
        IProcessHandle handle = await _options.ProcessHost.LaunchAsync(
            new ProcessLaunchRequest(Id, epoch, plan),
            ct).ConfigureAwait(false);

        IHarnessConnection connection = await OpenHarnessConnectionOrDisposeAsync(spec, handle, ct)
            .ConfigureAwait(false);

        await AttachRunningProcessAsync(handle, connection, epoch, ct).ConfigureAwait(false);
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
        return (mode, vendorSessionId, _agentEpoch);
    }

    private HarnessStartSpec BuildHarnessStartSpec(
        SessionSnapshot snap,
        StartMode mode,
        string vendorSessionId,
        ulong epoch) => new()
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
            AccountId = _options.AccountId ?? snap.AccountId,
        };

    private async Task<IHarnessConnection> OpenHarnessConnectionOrDisposeAsync(
        HarnessStartSpec spec,
        IProcessHandle handle,
        CancellationToken ct)
    {
        try
        {
            return await _options.Driver.OpenConnectionAsync(
                spec,
                handle,
                _options.PermissionPolicy,
                ct).ConfigureAwait(false);
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task AttachRunningProcessAsync(
        IProcessHandle handle,
        IHarnessConnection connection,
        ulong epoch,
        CancellationToken ct)
    {
        _processHandle = handle;
        _connection = connection;

        await AppendProcessEventAsync("spawned", handle.ProcessId, connection.VendorSessionId, epoch, ct).ConfigureAwait(false);
        await AppendProcessEventAsync("ready", handle.ProcessId, connection.VendorSessionId, epoch, ct).ConfigureAwait(false);

        CancellationTokenSource pumpCts = new();
        _processPumpCts = pumpCts;
        _linePumpTask = Task.Run(() => PumpLinesAsync(handle, epoch, pumpCts.Token), CancellationToken.None);
        _exitWatchTask = Task.Run(() => WatchExitAsync(handle, epoch, pumpCts.Token), CancellationToken.None);

        await AppendStateEventAsync(SessionState.WarmIdle).ConfigureAwait(false);
        ArmIdleTimer();
    }

    private Task<AgentEvent> AppendProcessEventAsync(
        string phase,
        int processId,
        string? vendorSessionId,
        ulong epoch,
        CancellationToken ct)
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
            VendorSessionId = vendorSessionId,
        };
        return AppendDurableAsync(evt, ct);
    }

    private async Task PumpLinesAsync(IProcessHandle handle, ulong epoch, CancellationToken ct)
    {
        try
        {
            await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine: 0, ct).ConfigureAwait(false))
            {
                await _commands.Writer.WriteAsync(new InboundLineCommand(epoch, line), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task WatchExitAsync(IProcessHandle handle, ulong epoch, CancellationToken ct)
    {
        try
        {
            ProcessExitInfo exit = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = _commands.Writer.TryWrite(new ProcessExitedCommand(epoch, exit));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CloseProcessAsync(bool emitExitEvent)
    {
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

        if (emitExitEvent && handle is not null)
        {
            AgentProcessEvent exited = new()
            {
                SessionId = Id,
                JournalEpoch = CurrentSnapshot.JournalEpoch,
                WorkerEpoch = CurrentSnapshot.WorkerEpoch,
                AgentEpoch = _agentEpoch,
                EventId = NextEventId(sourceLine: 0),
                Phase = "exited",
                ProcessId = handle.ProcessId,
                VendorSessionId = CurrentSnapshot.VendorSessionId,
                ExitReason = ProcessExitReason.Normal,
                ExitCode = 0,
            };
            await AppendDurableAsync(exited, CancellationToken.None).ConfigureAwait(false);
        }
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
            JournalEpoch = string.IsNullOrEmpty(rawEvent.JournalEpoch) ? current.JournalEpoch : rawEvent.JournalEpoch,
            WorkerEpoch = rawEvent.WorkerEpoch == 0 ? current.WorkerEpoch : rawEvent.WorkerEpoch,
            AgentEpoch = rawEvent.AgentEpoch == 0 ? _agentEpoch : rawEvent.AgentEpoch,
            PublishedAtUtc = rawEvent.PublishedAtUtc == default ? now : rawEvent.PublishedAtUtc,
            SourceTimestampUtc = rawEvent.SourceTimestampUtc == default ? now : rawEvent.SourceTimestampUtc,
            EventId = string.IsNullOrEmpty(rawEvent.EventId) ? NextEventId(rawEvent.SourceLine) : rawEvent.EventId,
        };

        AgentEvent stored = await _options.Journal.AppendAsync(normalized, current.LastSequence, ct).ConfigureAwait(false);
        SessionSnapshot next = SessionFold.Apply(current, stored);
        Interlocked.Exchange(ref _currentSnapshot, next);
        await _options.Registry.SaveAsync(next, ct).ConfigureAwait(false);

        _activeTurn?.StreamSink?.TryWrite(stored);
        return stored;
    }

    private void PublishVolatile(AgentEvent volatileEvent)
    {
        _inMemoryStore?.PublishLive(volatileEvent);
        _activeTurn?.StreamSink?.TryWrite(volatileEvent);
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

    private void DisposeIdleTimer()
    {
        ITimer? timer = Interlocked.Exchange(ref _idleTimer, null);
        timer?.Dispose();
    }

    private void OnIdleTimerFired(object? state)
    {
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = _commands.Writer.TryWrite(new SleepCommand("idle", tcs));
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

    private sealed class ActiveTurnState(
        string turnId,
        string sendKey,
        TaskCompletionSource<TurnResult>? completion,
        ChannelWriter<AgentEvent>? streamSink,
        Activity? activity,
        bool checkCacheMissOnResume,
        long startedTimestamp)
    {
        public string TurnId { get; } = turnId;
        public string SendKey { get; } = sendKey;
        public TaskCompletionSource<TurnResult>? Completion { get; } = completion;
        public ChannelWriter<AgentEvent>? StreamSink { get; } = streamSink;
        public Activity? Activity { get; } = activity;
        public bool CheckCacheMissOnResume { get; } = checkCacheMissOnResume;
        public long StartedTimestamp { get; } = startedTimestamp;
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
    }

    private abstract record SessionCommand;

    private sealed record SendCommand(
        PromptInput Prompt,
        SendOptions Options,
        TaskCompletionSource<TurnResult> Completion,
        ChannelWriter<AgentEvent>? StreamSink,
        CancellationToken CancellationToken) : SessionCommand;

    private sealed record InboundLineCommand(ulong AgentEpoch, TimestampedLine Line) : SessionCommand;

    private sealed record ProcessExitedCommand(ulong AgentEpoch, ProcessExitInfo ExitInfo) : SessionCommand;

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

    private sealed record SleepCommand(string Reason, TaskCompletionSource Completion) : SessionCommand;

    private sealed record CloseCommand(SessionCloseReason Reason, TaskCompletionSource Completion) : SessionCommand;
}
