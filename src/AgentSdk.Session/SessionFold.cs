using System.Collections.Frozen;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Session;

/// <summary>
/// Pure, deterministic event reducer producing immutable <see cref="SessionSnapshot"/> projections.
/// </summary>
/// <remarks>
/// <para>
/// <b>Idempotency and ordering:</b> durable events must carry strictly monotonic journal-assigned
/// <see cref="AgentEvent.Sequence"/> values. Events with <c>Sequence &gt; 0</c> and
/// <c>Sequence &lt;= state.LastSequence</c> are ignored so replaying overlapping ranges cannot
/// double-count token usage, cost, or completed turns. Events with <c>Sequence == 0</c> are not
/// deduplicated by sequence.
/// </para>
/// <para>
/// <b>Replay equivalence:</b> volatile live-only events (<see cref="ContentDeltaEvent"/> and
/// <see cref="FlowControlEvent"/>) are no-ops so live folding matches journal replay.
/// </para>
/// </remarks>
public static class SessionFold
{
    /// <summary>
    /// Default maximum number of idempotency send keys retained in <see cref="SessionSnapshot.AdmittedSendKeys"/>.
    /// </summary>
    public const int DefaultMaxAdmittedSendKeys = 1024;

    /// <summary>
    /// Folds a single <see cref="AgentEvent"/> into the given <see cref="SessionSnapshot"/> without side effects.
    /// </summary>
    /// <param name="state">The current session snapshot.</param>
    /// <param name="evt">The event to apply.</param>
    /// <returns>The next immutable session snapshot.</returns>
    public static SessionSnapshot Apply(SessionSnapshot state, AgentEvent evt) =>
        Apply(state, evt, treatProcessCostAsCumulative: false);

    /// <summary>
    /// Folds a single <see cref="AgentEvent"/> into the given <see cref="SessionSnapshot"/> without side effects.
    /// </summary>
    /// <param name="state">The current session snapshot.</param>
    /// <param name="evt">The event to apply.</param>
    /// <param name="treatProcessCostAsCumulative">
    /// When <see langword="true"/>, turn-total <see cref="UsageObservedEvent.EstimatedCostUsd"/> values are
    /// normalized as deltas against <see cref="SessionSnapshot.LastCumulativeProcessCostUsd"/> within an agent epoch.
    /// </param>
    /// <param name="maxAdmittedSendKeys">Maximum number of send keys retained in <see cref="SessionSnapshot.AdmittedSendKeys"/>.</param>
    /// <returns>The next immutable session snapshot.</returns>
    public static SessionSnapshot Apply(
        SessionSnapshot state,
        AgentEvent evt,
        bool treatProcessCostAsCumulative,
        int maxAdmittedSendKeys = DefaultMaxAdmittedSendKeys)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(evt);

        // Volatile live-only events never mutate durable state.
        if (evt is ContentDeltaEvent or FlowControlEvent)
        {
            return state;
        }

        // Skip duplicate durable events during replay (requires monotonic journal sequences > 0).
        if (evt.Sequence > 0 && evt.Sequence <= state.LastSequence)
        {
            return state;
        }

        FoldMetadata meta = ComputeMetadata(state, evt);
        return ApplyDurableEvent(state, evt, in meta, treatProcessCostAsCumulative, maxAdmittedSendKeys);
    }

    /// <summary>
    /// Replays a sequence of events starting from <paramref name="initial"/>.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(SessionSnapshot initial, IEnumerable<AgentEvent> events) =>
        Replay(initial, events, treatProcessCostAsCumulative: false);

    /// <summary>
    /// Replays a contiguous span of events starting from <paramref name="initial"/> without allocating an enumerator.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(SessionSnapshot initial, ReadOnlySpan<AgentEvent> events) =>
        Replay(initial, events, treatProcessCostAsCumulative: false, DefaultMaxAdmittedSendKeys);

    /// <summary>
    /// Replays a contiguous span of events starting from <paramref name="initial"/> without allocating an enumerator.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <param name="treatProcessCostAsCumulative">
    /// When <see langword="true"/>, turn-total <see cref="UsageObservedEvent.EstimatedCostUsd"/> values are
    /// normalized as deltas against <see cref="SessionSnapshot.LastCumulativeProcessCostUsd"/> within an agent epoch.
    /// </param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(
        SessionSnapshot initial,
        ReadOnlySpan<AgentEvent> events,
        bool treatProcessCostAsCumulative) =>
        Replay(initial, events, treatProcessCostAsCumulative, DefaultMaxAdmittedSendKeys);

    /// <summary>
    /// Replays a contiguous span of events starting from <paramref name="initial"/> without allocating an enumerator.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <param name="treatProcessCostAsCumulative">
    /// When <see langword="true"/>, turn-total <see cref="UsageObservedEvent.EstimatedCostUsd"/> values are
    /// normalized as deltas against <see cref="SessionSnapshot.LastCumulativeProcessCostUsd"/> within an agent epoch.
    /// </param>
    /// <param name="maxAdmittedSendKeys">Maximum number of send keys retained in <see cref="SessionSnapshot.AdmittedSendKeys"/>.</param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(
        SessionSnapshot initial,
        ReadOnlySpan<AgentEvent> events,
        bool treatProcessCostAsCumulative,
        int maxAdmittedSendKeys)
    {
        ArgumentNullException.ThrowIfNull(initial);

        if (events.IsEmpty)
        {
            return initial;
        }

        SessionFoldAccumulator accumulator = new(initial, treatProcessCostAsCumulative, maxAdmittedSendKeys);
        foreach (AgentEvent evt in events)
        {
            accumulator.Apply(evt);
        }

        return accumulator.ToSnapshot();
    }

    /// <summary>
    /// Replays a sequence of events starting from <paramref name="initial"/>.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <param name="treatProcessCostAsCumulative">
    /// When <see langword="true"/>, turn-total <see cref="UsageObservedEvent.EstimatedCostUsd"/> values are
    /// normalized as deltas against <see cref="SessionSnapshot.LastCumulativeProcessCostUsd"/> within an agent epoch.
    /// </param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(
        SessionSnapshot initial,
        IEnumerable<AgentEvent> events,
        bool treatProcessCostAsCumulative) =>
        Replay(initial, events, treatProcessCostAsCumulative, DefaultMaxAdmittedSendKeys);

    /// <summary>
    /// Replays a sequence of events starting from <paramref name="initial"/>.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <param name="treatProcessCostAsCumulative">
    /// When <see langword="true"/>, turn-total <see cref="UsageObservedEvent.EstimatedCostUsd"/> values are
    /// normalized as deltas against <see cref="SessionSnapshot.LastCumulativeProcessCostUsd"/> within an agent epoch.
    /// </param>
    /// <param name="maxAdmittedSendKeys">Maximum number of send keys retained in <see cref="SessionSnapshot.AdmittedSendKeys"/>.</param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(
        SessionSnapshot initial,
        IEnumerable<AgentEvent> events,
        bool treatProcessCostAsCumulative,
        int maxAdmittedSendKeys)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(events);

        if (events is AgentEvent[] array)
        {
            return Replay(initial, array.AsSpan(), treatProcessCostAsCumulative, maxAdmittedSendKeys);
        }

        if (events is List<AgentEvent> list)
        {
            return Replay(initial, CollectionsMarshal.AsSpan(list), treatProcessCostAsCumulative, maxAdmittedSendKeys);
        }

        SessionFoldAccumulator accumulator = new(initial, treatProcessCostAsCumulative, maxAdmittedSendKeys);
        foreach (AgentEvent evt in events)
        {
            accumulator.Apply(evt);
        }

        return accumulator.ToSnapshot();
    }

    private static FoldMetadata ComputeMetadata(SessionSnapshot state, AgentEvent evt)
    {
        ulong lastSeq = evt.Sequence > state.LastSequence ? evt.Sequence : state.LastSequence;
        string journalEpoch = string.IsNullOrEmpty(evt.JournalEpoch) ? state.JournalEpoch : evt.JournalEpoch;
        ulong workerEpoch = evt.WorkerEpoch > state.WorkerEpoch ? evt.WorkerEpoch : state.WorkerEpoch;
        ulong agentEpoch = evt.AgentEpoch > state.AgentEpoch ? evt.AgentEpoch : state.AgentEpoch;
        decimal? lastCumulativeCost = evt.AgentEpoch > 0 && evt.AgentEpoch != state.AgentEpoch
            ? null
            : state.LastCumulativeProcessCostUsd;
        ulong lastSourceLine = evt.AgentEpoch > state.AgentEpoch
            ? evt.SourceLine
            : evt.SourceLine > state.LastProcessedSourceLine
                ? evt.SourceLine
                : state.LastProcessedSourceLine;
        DateTimeOffset updatedAt = evt.PublishedAtUtc != default
            ? evt.PublishedAtUtc
            : evt.SourceTimestampUtc != default
                ? evt.SourceTimestampUtc
                : state.UpdatedAtUtc;

        return new FoldMetadata(lastSeq, journalEpoch, workerEpoch, agentEpoch, lastCumulativeCost, lastSourceLine, updatedAt);
    }

    private static SessionSnapshot ApplyDurableEvent(
        SessionSnapshot state,
        AgentEvent evt,
        in FoldMetadata meta,
        bool treatProcessCostAsCumulative,
        int maxAdmittedSendKeys) =>
        evt switch
        {
            SessionStateChangedEvent stateChanged => ApplyStateChanged(state, stateChanged, in meta),
            TurnEvent turn => ApplyTurnEvent(state, turn, in meta),
            BackgroundTasksChangedEvent bg => ApplyBackgroundTasksChanged(state, bg, in meta),
            UsageObservedEvent usage => ApplyUsage(state, usage, in meta, treatProcessCostAsCumulative),
            QuotaObservedEvent quota when string.Equals(quota.Status, "rejected", StringComparison.OrdinalIgnoreCase) => ApplyQuotaRejected(state, quota, in meta),
            AgentProcessEvent proc => ApplyProcessEvent(state, proc, in meta),
            InteractionRequestedEvent requested => ApplyInteractionRequested(state, requested, in meta),
            InteractionResolvedEvent resolved => ApplyInteractionResolved(state, resolved, in meta),
            SendAdmittedEvent admitted when !string.IsNullOrEmpty(admitted.SendKey) => ApplySendAdmitted(state, admitted, in meta, maxAdmittedSendKeys),
            NoticeEvent notice => ApplyNotice(state, notice, in meta),
            UnknownAgentEvent => ApplyUnknown(state, in meta),
            _ => ApplyMetadataOnly(state, in meta),
        };

    private static SessionSnapshot ApplyMetadataOnly(SessionSnapshot state, in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
        };

    private static SessionSnapshot ApplyStateChanged(SessionSnapshot state, SessionStateChangedEvent evt, in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            State = evt.State,
            LastDetail = evt.Detail ?? state.LastDetail,
            SleepReason = evt.SleepReason,
            WakeAtUtc = evt.WakeAtUtc,
            ActiveBackgroundTasks = evt.State is SessionState.AsleepIdle or SessionState.Closed
                ? FrozenDictionary<string, BackgroundTaskInfo>.Empty
                : state.ActiveBackgroundTasks,
        };

    private static SessionSnapshot ApplyBackgroundTasksChanged(
        SessionSnapshot state,
        BackgroundTasksChangedEvent evt,
        in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            ActiveBackgroundTasks = BuildActiveBackgroundTasks(evt.ActiveTasks),
        };

    private static FrozenDictionary<string, BackgroundTaskInfo> BuildActiveBackgroundTasks(
        IReadOnlyList<BackgroundTaskInfo> activeTasks)
    {
        if (activeTasks.Count == 0)
        {
            return FrozenDictionary<string, BackgroundTaskInfo>.Empty;
        }

        Dictionary<string, BackgroundTaskInfo> map = new(activeTasks.Count, StringComparer.Ordinal);
        foreach (BackgroundTaskInfo task in activeTasks)
        {
            map[task.TaskId] = task;
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static SessionSnapshot ApplyTurnEvent(SessionSnapshot state, TurnEvent turn, in FoldMetadata meta)
    {
        if (!turn.IsCompleted)
        {
            return state with
            {
                LastSequence = meta.LastSequence,
                JournalEpoch = meta.JournalEpoch,
                WorkerEpoch = meta.WorkerEpoch,
                AgentEpoch = meta.AgentEpoch,
                LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
                LastProcessedSourceLine = meta.LastProcessedSourceLine,
                UpdatedAtUtc = meta.UpdatedAtUtc,
                ActiveTurnId = turn.TurnId,
                State = SessionState.RunningTurn,
                SleepReason = null,
                WakeAtUtc = null,
            };
        }

        string? activeTurnId = string.Equals(state.ActiveTurnId, turn.TurnId, StringComparison.Ordinal)
            ? null
            : state.ActiveTurnId;

        (SessionState nextState, string? sleepReason, DateTimeOffset? wakeAtUtc) = ComputeCompletedTurnTransition(
            state.State,
            state.SleepReason,
            state.WakeAtUtc,
            state.PendingInteractions.Count > 0,
            turn);

        bool isAutonomous = turn.Origin == TurnOrigin.Autonomous;
        return state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            ActiveTurnId = activeTurnId,
            CompletedTurns = isAutonomous ? state.CompletedTurns : state.CompletedTurns + 1,
            CompletedAutonomousTurns = isAutonomous ? state.CompletedAutonomousTurns + 1 : state.CompletedAutonomousTurns,
            State = nextState,
            SleepReason = sleepReason,
            WakeAtUtc = wakeAtUtc,
            ActiveBackgroundTasks = nextState == SessionState.AsleepIdle
                ? FrozenDictionary<string, BackgroundTaskInfo>.Empty
                : state.ActiveBackgroundTasks,
            LastDetail = turn.StopReason ?? state.LastDetail,
        };
    }

    private static SessionSnapshot ApplyQuotaRejected(SessionSnapshot state, QuotaObservedEvent quota, in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            State = SessionState.AsleepIdle,
            SleepReason = "quota",
            WakeAtUtc = quota.ResetsAtUtc,
            ActiveBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty,
            LastDetail = quota.LimitingWindow is not null
                ? string.Concat("Quota rejected (", quota.LimitingWindow, ")")
                : "Quota rejected",
        };

    private static SessionSnapshot ApplyProcessEvent(SessionSnapshot state, AgentProcessEvent proc, in FoldMetadata meta)
    {
        string? vendorSessionId = !string.IsNullOrEmpty(proc.VendorSessionId) ? proc.VendorSessionId : state.VendorSessionId;
        ProcessIdentity? resolvedIdentity = proc.ProcessIdentity
            ?? (proc.ProcessId is { } pid ? new ProcessIdentity(pid, 0) : state.ActiveProcess);

        if (string.Equals(proc.Phase, "spawned", StringComparison.OrdinalIgnoreCase))
        {
            return ApplyMetadataWithProcess(state, in meta, vendorSessionId, resolvedIdentity, resetCumulativeCost: true, resetFailures: false, detail: null);
        }

        if (string.Equals(proc.Phase, "ready", StringComparison.OrdinalIgnoreCase)
            || string.Equals(proc.Phase, "reattached", StringComparison.OrdinalIgnoreCase))
        {
            return ApplyMetadataWithProcess(state, in meta, vendorSessionId, resolvedIdentity, resetCumulativeCost: false, resetFailures: true, detail: null);
        }

        if (string.Equals(proc.Phase, "exited", StringComparison.OrdinalIgnoreCase))
        {
            return state with
            {
                LastSequence = meta.LastSequence,
                JournalEpoch = meta.JournalEpoch,
                WorkerEpoch = meta.WorkerEpoch,
                AgentEpoch = meta.AgentEpoch,
                LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
                LastProcessedSourceLine = meta.LastProcessedSourceLine,
                UpdatedAtUtc = meta.UpdatedAtUtc,
                VendorSessionId = vendorSessionId,
                ActiveProcess = null,
                ActiveBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty,
                ConsecutiveProcessFailures = ComputeExitFailures(state.ConsecutiveProcessFailures, proc.ExitReason),
                LastDetail = FormatProcessExitedDetail(proc.ExitReason),
            };
        }

        return state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            VendorSessionId = vendorSessionId,
        };
    }

    private static string FormatProcessExitedDetail(ProcessExitReason exitReason) =>
        exitReason switch
        {
            ProcessExitReason.Normal => "Process exited (Normal)",
            ProcessExitReason.NonZeroExit => "Process exited (NonZeroExit)",
            ProcessExitReason.Signaled => "Process exited (Signaled)",
            ProcessExitReason.Timeout => "Process exited (Timeout)",
            ProcessExitReason.Crash => "Process exited (Crash)",
            ProcessExitReason.Oom => "Process exited (Oom)",
            ProcessExitReason.WatchdogKilled => "Process exited (WatchdogKilled)",
            ProcessExitReason.LeaseExpired => "Process exited (LeaseExpired)",
            ProcessExitReason.HolderLost => "Process exited (HolderLost)",
            ProcessExitReason.MemoryLimitExceeded => "Process exited (MemoryLimitExceeded)",
            ProcessExitReason.OutputLimitExceeded => "Process exited (OutputLimitExceeded)",
            _ => string.Concat("Process exited (", exitReason.ToString(), ")"),
        };

    private static SessionSnapshot ApplyMetadataWithProcess(
        SessionSnapshot state,
        in FoldMetadata meta,
        string? vendorSessionId,
        ProcessIdentity? activeProcess,
        bool resetCumulativeCost,
        bool resetFailures,
        string? detail) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = resetCumulativeCost ? null : meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            VendorSessionId = vendorSessionId,
            ActiveProcess = activeProcess,
            ConsecutiveProcessFailures = resetFailures ? 0 : state.ConsecutiveProcessFailures,
            LastDetail = detail ?? state.LastDetail,
        };

    private static SessionSnapshot ApplyUsage(
        SessionSnapshot state,
        UsageObservedEvent usage,
        in FoldMetadata meta,
        bool treatProcessCostAsCumulative)
    {
        (decimal costDelta, decimal? nextCumulative) = ComputeUsageCostDelta(
            usage,
            meta.LastCumulativeProcessCostUsd,
            treatProcessCostAsCumulative);

        return state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            TotalInputTokens = state.TotalInputTokens + usage.InputTokens,
            TotalOutputTokens = state.TotalOutputTokens + usage.OutputTokens,
            TotalCacheReadTokens = state.TotalCacheReadTokens + usage.CacheReadTokens,
            TotalCacheWrite5mTokens = state.TotalCacheWrite5mTokens + usage.CacheWrite5mTokens,
            TotalCacheWrite1hTokens = state.TotalCacheWrite1hTokens + usage.CacheWrite1hTokens,
            TotalCacheWriteTokens = state.TotalCacheWriteTokens + usage.CacheWrite5mTokens + usage.CacheWrite1hTokens,
            TotalSpentUsd = state.TotalSpentUsd + costDelta,
            LastCumulativeProcessCostUsd = nextCumulative,
            LastCacheReadRatio = usage.CacheReadRatio,
        };
    }

    private static SessionSnapshot ApplyInteractionRequested(
        SessionSnapshot state,
        InteractionRequestedEvent requested,
        in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            PendingInteractions = AddPendingInteraction(state.PendingInteractions, requested, meta.UpdatedAtUtc),
        };

    private static SessionSnapshot ApplyInteractionResolved(
        SessionSnapshot state,
        InteractionResolvedEvent resolved,
        in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            PendingInteractions = RemovePendingInteraction(state.PendingInteractions, resolved.InteractionId),
        };

    private static SessionSnapshot ApplySendAdmitted(
        SessionSnapshot state,
        SendAdmittedEvent admitted,
        in FoldMetadata meta,
        int maxAdmittedSendKeys) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            AdmittedSendKeys = AddSendKey(state.AdmittedSendKeys, admitted.SendKey, maxAdmittedSendKeys),
        };

    private static SessionSnapshot ApplyNotice(SessionSnapshot state, NoticeEvent notice, in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            LastDetail = notice.Message,
        };

    private static SessionSnapshot ApplyUnknown(SessionSnapshot state, in FoldMetadata meta) =>
        state with
        {
            LastSequence = meta.LastSequence,
            JournalEpoch = meta.JournalEpoch,
            WorkerEpoch = meta.WorkerEpoch,
            AgentEpoch = meta.AgentEpoch,
            LastCumulativeProcessCostUsd = meta.LastCumulativeProcessCostUsd,
            LastProcessedSourceLine = meta.LastProcessedSourceLine,
            UpdatedAtUtc = meta.UpdatedAtUtc,
            UnknownEventCount = state.UnknownEventCount + 1,
        };

    private static int ComputeExitFailures(int currentFailures, ProcessExitReason exitReason) =>
        exitReason switch
        {
            ProcessExitReason.NonZeroExit
            or ProcessExitReason.Crash
            or ProcessExitReason.Oom
            or ProcessExitReason.WatchdogKilled
            or ProcessExitReason.LeaseExpired
            or ProcessExitReason.HolderLost
            or ProcessExitReason.MemoryLimitExceeded
            or ProcessExitReason.OutputLimitExceeded => currentFailures + 1,
            ProcessExitReason.Normal or ProcessExitReason.Signaled => 0,
            _ => currentFailures,
        };

    private static (decimal CostDelta, decimal? NextCumulative) ComputeUsageCostDelta(
        UsageObservedEvent usage,
        decimal? lastCumulative,
        bool treatProcessCostAsCumulative)
    {
        if (usage.EstimatedCostUsd is not { } reportedCost)
        {
            return (0m, lastCumulative);
        }

        if (treatProcessCostAsCumulative && usage.IsTurnTotal)
        {
            decimal delta = lastCumulative is { } prev && reportedCost >= prev
                ? reportedCost - prev
                : reportedCost;
            return (delta, reportedCost);
        }

        return (reportedCost, lastCumulative);
    }

    private static (SessionState NextState, string? SleepReason, DateTimeOffset? WakeAtUtc) ComputeCompletedTurnTransition(
        SessionState currentState,
        string? currentSleepReason,
        DateTimeOffset? currentWakeAtUtc,
        bool hasPendingInteractions,
        TurnEvent turn)
    {
        if (turn.Outcome == TurnOutcome.QuotaLimit)
        {
            return (SessionState.AsleepIdle, "quota", turn.QuotaResetAtUtc ?? currentWakeAtUtc);
        }

        if (turn.Outcome == TurnOutcome.Yielded)
        {
            return (
                hasPendingInteractions ? SessionState.WaitingExternal : currentState,
                currentSleepReason,
                currentWakeAtUtc);
        }

        if (currentState == SessionState.RunningTurn)
        {
            return (
                hasPendingInteractions ? SessionState.WaitingExternal : SessionState.WarmIdle,
                null,
                null);
        }

        return (currentState, currentSleepReason, currentWakeAtUtc);
    }

    private static Dictionary<string, PendingInteraction> AddPendingInteraction(
        IReadOnlyDictionary<string, PendingInteraction> existing,
        InteractionRequestedEvent requested,
        DateTimeOffset requestedAtUtc)
    {
        Dictionary<string, PendingInteraction> copy = new(existing.Count + 1, StringComparer.Ordinal);
        foreach (KeyValuePair<string, PendingInteraction> kvp in existing)
        {
            copy[kvp.Key] = kvp.Value;
        }

        copy[requested.InteractionId] = new PendingInteraction(
            requested.InteractionId,
            requested.Kind,
            requested.Title,
            requested.PayloadJson,
            requested.Options,
            requestedAtUtc);

        return copy;
    }

    private static IReadOnlyDictionary<string, PendingInteraction> RemovePendingInteraction(
        IReadOnlyDictionary<string, PendingInteraction> existing,
        string interactionId)
    {
        if (!existing.ContainsKey(interactionId))
        {
            return existing;
        }

        if (existing.Count == 1)
        {
            return FrozenDictionary<string, PendingInteraction>.Empty;
        }

        Dictionary<string, PendingInteraction> copy = new(existing.Count - 1, StringComparer.Ordinal);
        foreach (KeyValuePair<string, PendingInteraction> kvp in existing)
        {
            if (!string.Equals(kvp.Key, interactionId, StringComparison.Ordinal))
            {
                copy[kvp.Key] = kvp.Value;
            }
        }

        return copy;
    }

    private static HashSet<string> AddSendKey(IReadOnlySet<string> existing, string sendKey, int maxAdmittedSendKeys)
    {
        int limit = maxAdmittedSendKeys > 0 ? maxAdmittedSendKeys : DefaultMaxAdmittedSendKeys;
        if (existing.Contains(sendKey))
        {
            return existing is HashSet<string> existingSet && existingSet.Count <= limit
                ? existingSet
                : CopyBoundedSet(existing, limit, newKey: null);
        }

        return CopyBoundedSet(existing, limit, sendKey);
    }

    private static HashSet<string> CopyBoundedSet(IReadOnlySet<string> existing, int limit, string? newKey)
    {
        int requiredNew = newKey is null ? 0 : 1;
        int skip = existing.Count + requiredNew > limit
            ? existing.Count + requiredNew - limit
            : 0;
        HashSet<string> copy = new(Math.Min(existing.Count + requiredNew, limit), StringComparer.Ordinal);
        int index = 0;
        if (existing is HashSet<string> existingSet)
        {
            foreach (string key in existingSet)
            {
                if (index++ >= skip)
                {
                    copy.Add(key);
                }
            }
        }
        else
        {
            foreach (string key in existing)
            {
                if (index++ >= skip)
                {
                    copy.Add(key);
                }
            }
        }

        if (newKey is not null)
        {
            copy.Add(newKey);
        }

        return copy;
    }

    private readonly record struct FoldMetadata(
        ulong LastSequence,
        string JournalEpoch,
        ulong WorkerEpoch,
        ulong AgentEpoch,
        decimal? LastCumulativeProcessCostUsd,
        ulong LastProcessedSourceLine,
        DateTimeOffset UpdatedAtUtc);

    private ref struct SessionFoldAccumulator
    {
        private readonly SessionSnapshot _initial;
        private readonly bool _treatProcessCostAsCumulative;
        private readonly int _maxAdmittedSendKeys;
        private Dictionary<string, PendingInteraction>? _pendingInteractions;
        private HashSet<string>? _admittedSendKeys;
        private Queue<string>? _admittedSendKeyOrder;
        private bool _hasDurableMutation;

        private string? _vendorSessionId;
        private SessionState _state;
        private string? _sleepReason;
        private DateTimeOffset? _wakeAtUtc;
        private string? _activeTurnId;
        private ulong _lastSequence;
        private string _journalEpoch;
        private ulong _workerEpoch;
        private ulong _agentEpoch;
        private ulong _lastProcessedSourceLine;
        private ProcessIdentity? _activeProcess;
        private int _consecutiveProcessFailures;
        private ulong _totalInputTokens;
        private ulong _totalOutputTokens;
        private ulong _totalCacheReadTokens;
        private ulong _totalCacheWrite5mTokens;
        private ulong _totalCacheWrite1hTokens;
        private ulong _totalCacheWriteTokens;
        private decimal _totalSpentUsd;
        private decimal? _lastCumulativeProcessCostUsd;
        private double _lastCacheReadRatio;
        private int _completedTurns;
        private int _completedAutonomousTurns;
        private IReadOnlyDictionary<string, BackgroundTaskInfo> _activeBackgroundTasks;
        private int _unknownEventCount;
        private string? _lastDetail;
        private DateTimeOffset _updatedAtUtc;

        public SessionFoldAccumulator(
            SessionSnapshot initial,
            bool treatProcessCostAsCumulative,
            int maxAdmittedSendKeys)
        {
            _initial = initial;
            _treatProcessCostAsCumulative = treatProcessCostAsCumulative;
            _maxAdmittedSendKeys = maxAdmittedSendKeys > 0 ? maxAdmittedSendKeys : DefaultMaxAdmittedSendKeys;

            _vendorSessionId = initial.VendorSessionId;
            _state = initial.State;
            _sleepReason = initial.SleepReason;
            _wakeAtUtc = initial.WakeAtUtc;
            _activeTurnId = initial.ActiveTurnId;
            _lastSequence = initial.LastSequence;
            _journalEpoch = initial.JournalEpoch;
            _workerEpoch = initial.WorkerEpoch;
            _agentEpoch = initial.AgentEpoch;
            _lastProcessedSourceLine = initial.LastProcessedSourceLine;
            _activeProcess = initial.ActiveProcess;
            _consecutiveProcessFailures = initial.ConsecutiveProcessFailures;
            _totalInputTokens = initial.TotalInputTokens;
            _totalOutputTokens = initial.TotalOutputTokens;
            _totalCacheReadTokens = initial.TotalCacheReadTokens;
            _totalCacheWrite5mTokens = initial.TotalCacheWrite5mTokens;
            _totalCacheWrite1hTokens = initial.TotalCacheWrite1hTokens;
            _totalCacheWriteTokens = initial.TotalCacheWriteTokens;
            _totalSpentUsd = initial.TotalSpentUsd;
            _lastCumulativeProcessCostUsd = initial.LastCumulativeProcessCostUsd;
            _lastCacheReadRatio = initial.LastCacheReadRatio;
            _completedTurns = initial.CompletedTurns;
            _completedAutonomousTurns = initial.CompletedAutonomousTurns;
            _activeBackgroundTasks = initial.ActiveBackgroundTasks;
            _unknownEventCount = initial.UnknownEventCount;
            _lastDetail = initial.LastDetail;
            _updatedAtUtc = initial.UpdatedAtUtc;
        }

        public void Apply(AgentEvent evt)
        {
            ArgumentNullException.ThrowIfNull(evt);

            if (evt is ContentDeltaEvent or FlowControlEvent)
            {
                return;
            }

            if (evt.Sequence > 0 && evt.Sequence <= _lastSequence)
            {
                return;
            }

            _hasDurableMutation = true;
            AdvanceMetadata(evt);
            ApplyDurableEvent(evt);
        }

        public SessionSnapshot ToSnapshot() =>
            !_hasDurableMutation
                ? _initial
                : _initial with
                {
                    VendorSessionId = _vendorSessionId,
                    State = _state,
                    SleepReason = _sleepReason,
                    WakeAtUtc = _wakeAtUtc,
                    ActiveTurnId = _activeTurnId,
                    LastSequence = _lastSequence,
                    JournalEpoch = _journalEpoch,
                    WorkerEpoch = _workerEpoch,
                    AgentEpoch = _agentEpoch,
                    LastProcessedSourceLine = _lastProcessedSourceLine,
                    ActiveProcess = _activeProcess,
                    ConsecutiveProcessFailures = _consecutiveProcessFailures,
                    TotalInputTokens = _totalInputTokens,
                    TotalOutputTokens = _totalOutputTokens,
                    TotalCacheReadTokens = _totalCacheReadTokens,
                    TotalCacheWrite5mTokens = _totalCacheWrite5mTokens,
                    TotalCacheWrite1hTokens = _totalCacheWrite1hTokens,
                    TotalCacheWriteTokens = _totalCacheWriteTokens,
                    TotalSpentUsd = _totalSpentUsd,
                    LastCumulativeProcessCostUsd = _lastCumulativeProcessCostUsd,
                    LastCacheReadRatio = _lastCacheReadRatio,
                    CompletedTurns = _completedTurns,
                    CompletedAutonomousTurns = _completedAutonomousTurns,
                    ActiveBackgroundTasks = _activeBackgroundTasks,
                    UnknownEventCount = _unknownEventCount,
                    LastDetail = _lastDetail,
                    UpdatedAtUtc = _updatedAtUtc,
                    PendingInteractions = _pendingInteractions is { Count: > 0 }
                        ? _pendingInteractions
                        : _pendingInteractions is not null
                            ? FrozenDictionary<string, PendingInteraction>.Empty
                            : _initial.PendingInteractions,
                    AdmittedSendKeys = _admittedSendKeys ?? _initial.AdmittedSendKeys,
                };

        private Dictionary<string, PendingInteraction> EnsurePendingInteractions()
        {
            if (_pendingInteractions is not null)
            {
                return _pendingInteractions;
            }

            _pendingInteractions = new Dictionary<string, PendingInteraction>(_initial.PendingInteractions.Count + 1, StringComparer.Ordinal);
            foreach (KeyValuePair<string, PendingInteraction> kvp in _initial.PendingInteractions)
            {
                _pendingInteractions[kvp.Key] = kvp.Value;
            }

            return _pendingInteractions;
        }

        private (HashSet<string> Keys, Queue<string> Order) EnsureAdmittedSendKeys()
        {
            if (_admittedSendKeys is not null && _admittedSendKeyOrder is not null)
            {
                return (_admittedSendKeys, _admittedSendKeyOrder);
            }

            IReadOnlySet<string> initialKeys = _initial.AdmittedSendKeys;
            int capacity = Math.Min(initialKeys.Count + 1, _maxAdmittedSendKeys);
            HashSet<string> set = new(capacity, StringComparer.Ordinal);
            Queue<string> order = new(capacity);
            int skip = initialKeys.Count > _maxAdmittedSendKeys
                ? initialKeys.Count - _maxAdmittedSendKeys
                : 0;
            int idx = 0;
            foreach (string key in initialKeys)
            {
                if (idx++ >= skip && set.Add(key))
                {
                    order.Enqueue(key);
                }
            }

            _admittedSendKeys = set;
            _admittedSendKeyOrder = order;
            return (set, order);
        }

        private void AdvanceMetadata(AgentEvent evt)
        {
            if (evt.Sequence > _lastSequence)
            {
                _lastSequence = evt.Sequence;
            }

            if (!string.IsNullOrEmpty(evt.JournalEpoch))
            {
                _journalEpoch = evt.JournalEpoch;
            }

            if (evt.WorkerEpoch > _workerEpoch)
            {
                _workerEpoch = evt.WorkerEpoch;
            }

            if (evt.AgentEpoch > 0 && evt.AgentEpoch != _agentEpoch)
            {
                _lastCumulativeProcessCostUsd = null;
            }

            if (evt.AgentEpoch > _agentEpoch)
            {
                _agentEpoch = evt.AgentEpoch;
                _lastProcessedSourceLine = evt.SourceLine;
            }
            else if (evt.SourceLine > _lastProcessedSourceLine)
            {
                _lastProcessedSourceLine = evt.SourceLine;
            }

            if (evt.PublishedAtUtc != default)
            {
                _updatedAtUtc = evt.PublishedAtUtc;
            }
            else if (evt.SourceTimestampUtc != default)
            {
                _updatedAtUtc = evt.SourceTimestampUtc;
            }
        }

        private void ApplyDurableEvent(AgentEvent evt)
        {
            switch (evt)
            {
                case SessionStateChangedEvent stateChanged:
                    ApplyStateChangedEvent(stateChanged);
                    break;
                case TurnEvent turn:
                    ApplyTurnEvent(turn);
                    break;
                case BackgroundTasksChangedEvent bg:
                    _activeBackgroundTasks = BuildActiveBackgroundTasks(bg.ActiveTasks);
                    break;
                case UsageObservedEvent usage:
                    ApplyUsageEvent(usage);
                    break;
                case QuotaObservedEvent quota when string.Equals(quota.Status, "rejected", StringComparison.OrdinalIgnoreCase):
                    ApplyQuotaRejectedEvent(quota);
                    break;
                case AgentProcessEvent proc:
                    ApplyProcessEvent(proc);
                    break;
                case InteractionRequestedEvent requested:
                    ApplyInteractionRequestedEvent(requested);
                    break;
                case InteractionResolvedEvent resolved:
                    ApplyInteractionResolvedEvent(resolved);
                    break;
                case SendAdmittedEvent admitted when !string.IsNullOrEmpty(admitted.SendKey):
                    AddSendKey(admitted.SendKey);
                    break;
                case NoticeEvent notice:
                    _lastDetail = notice.Message;
                    break;
                case UnknownAgentEvent:
                    _unknownEventCount++;
                    break;
            }
        }

        private void ApplyStateChangedEvent(SessionStateChangedEvent stateChanged)
        {
            _state = stateChanged.State;
            _lastDetail = stateChanged.Detail ?? _lastDetail;
            _sleepReason = stateChanged.SleepReason;
            _wakeAtUtc = stateChanged.WakeAtUtc;
            if (stateChanged.State is SessionState.AsleepIdle or SessionState.Closed)
            {
                _activeBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty;
            }
        }

        private void ApplyQuotaRejectedEvent(QuotaObservedEvent quota)
        {
            _state = SessionState.AsleepIdle;
            _sleepReason = "quota";
            _wakeAtUtc = quota.ResetsAtUtc;
            _activeBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty;
            _lastDetail = quota.LimitingWindow is not null
                ? string.Concat("Quota rejected (", quota.LimitingWindow, ")")
                : "Quota rejected";
        }

        private void ApplyInteractionRequestedEvent(InteractionRequestedEvent requested)
        {
            EnsurePendingInteractions()[requested.InteractionId] = new PendingInteraction(
                requested.InteractionId,
                requested.Kind,
                requested.Title,
                requested.PayloadJson,
                requested.Options,
                _updatedAtUtc);
        }

        private void ApplyInteractionResolvedEvent(InteractionResolvedEvent resolved)
        {
            if (_pendingInteractions is not null)
            {
                _pendingInteractions.Remove(resolved.InteractionId);
            }
            else if (_initial.PendingInteractions.ContainsKey(resolved.InteractionId))
            {
                EnsurePendingInteractions().Remove(resolved.InteractionId);
            }
        }

        private void ApplyTurnEvent(TurnEvent turn)
        {
            if (!turn.IsCompleted)
            {
                _activeTurnId = turn.TurnId;
                _state = SessionState.RunningTurn;
                _sleepReason = null;
                _wakeAtUtc = null;
                return;
            }

            if (string.Equals(_activeTurnId, turn.TurnId, StringComparison.Ordinal))
            {
                _activeTurnId = null;
            }

            int pendingCount = _pendingInteractions?.Count ?? _initial.PendingInteractions.Count;
            (_state, _sleepReason, _wakeAtUtc) = ComputeCompletedTurnTransition(
                _state,
                _sleepReason,
                _wakeAtUtc,
                pendingCount > 0,
                turn);
            if (_state == SessionState.AsleepIdle)
            {
                _activeBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty;
            }

            if (turn.Origin == TurnOrigin.Autonomous)
            {
                _completedAutonomousTurns++;
            }
            else
            {
                _completedTurns++;
            }

            _lastDetail = turn.StopReason ?? _lastDetail;
        }

        private void ApplyUsageEvent(UsageObservedEvent usage)
        {
            (decimal costDelta, decimal? nextCumulative) = ComputeUsageCostDelta(
                usage,
                _lastCumulativeProcessCostUsd,
                _treatProcessCostAsCumulative);
            _totalInputTokens += usage.InputTokens;
            _totalOutputTokens += usage.OutputTokens;
            _totalCacheReadTokens += usage.CacheReadTokens;
            _totalCacheWrite5mTokens += usage.CacheWrite5mTokens;
            _totalCacheWrite1hTokens += usage.CacheWrite1hTokens;
            _totalCacheWriteTokens += usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;
            _totalSpentUsd += costDelta;
            _lastCumulativeProcessCostUsd = nextCumulative;
            _lastCacheReadRatio = usage.CacheReadRatio;
        }

        private void ApplyProcessEvent(AgentProcessEvent proc)
        {
            if (!string.IsNullOrEmpty(proc.VendorSessionId))
            {
                _vendorSessionId = proc.VendorSessionId;
            }

            ProcessIdentity? resolvedIdentity = proc.ProcessIdentity
                ?? (proc.ProcessId is { } pid ? new ProcessIdentity(pid, 0) : _activeProcess);

            if (string.Equals(proc.Phase, "spawned", StringComparison.OrdinalIgnoreCase))
            {
                _activeProcess = resolvedIdentity;
                _lastCumulativeProcessCostUsd = null;
            }
            else if (string.Equals(proc.Phase, "ready", StringComparison.OrdinalIgnoreCase)
                || string.Equals(proc.Phase, "reattached", StringComparison.OrdinalIgnoreCase))
            {
                _activeProcess = resolvedIdentity;
                _consecutiveProcessFailures = 0;
            }
            else if (string.Equals(proc.Phase, "exited", StringComparison.OrdinalIgnoreCase))
            {
                _activeProcess = null;
                _activeBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty;
                _consecutiveProcessFailures = ComputeExitFailures(_consecutiveProcessFailures, proc.ExitReason);
                _lastDetail = FormatProcessExitedDetail(proc.ExitReason);
            }
        }

        private void AddSendKey(string sendKey)
        {
            if (_admittedSendKeys is null && _initial.AdmittedSendKeys.Contains(sendKey) && _initial.AdmittedSendKeys.Count <= _maxAdmittedSendKeys)
            {
                return;
            }

            (HashSet<string> keys, Queue<string> order) = EnsureAdmittedSendKeys();
            if (!keys.Add(sendKey))
            {
                return;
            }

            order.Enqueue(sendKey);
            while (keys.Count > _maxAdmittedSendKeys)
            {
                string oldest = order.Dequeue();
                keys.Remove(oldest);
            }
        }
    }
}
