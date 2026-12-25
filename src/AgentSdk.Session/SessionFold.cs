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
        Apply(state, evt, treatProcessCostAsCumulative: false, DefaultMaxAdmittedSendKeys);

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

        SessionSnapshot updated = state with
        {
            LastSequence = lastSeq,
            JournalEpoch = journalEpoch,
            WorkerEpoch = workerEpoch,
            AgentEpoch = agentEpoch,
            LastCumulativeProcessCostUsd = lastCumulativeCost,
            LastProcessedSourceLine = lastSourceLine,
            UpdatedAtUtc = updatedAt,
        };

        return ApplyDurableEvent(updated, evt, updatedAt, treatProcessCostAsCumulative, maxAdmittedSendKeys);
    }

    private static SessionSnapshot ApplyDurableEvent(
        SessionSnapshot updated,
        AgentEvent evt,
        DateTimeOffset updatedAt,
        bool treatProcessCostAsCumulative,
        int maxAdmittedSendKeys) =>
        evt switch
        {
            SessionStateChangedEvent stateChanged => updated with
            {
                State = stateChanged.State,
                LastDetail = stateChanged.Detail ?? updated.LastDetail,
                SleepReason = stateChanged.SleepReason,
                WakeAtUtc = stateChanged.WakeAtUtc,
            },
            TurnEvent turn when !turn.IsCompleted => updated with
            {
                ActiveTurnId = turn.TurnId,
                State = SessionState.RunningTurn,
                SleepReason = null,
                WakeAtUtc = null,
            },
            TurnEvent turn => ApplyCompletedTurn(updated, turn),
            UsageObservedEvent usage => ApplyUsage(updated, usage, treatProcessCostAsCumulative),
            QuotaObservedEvent quota when string.Equals(quota.Status, "rejected", StringComparison.OrdinalIgnoreCase) => updated with
            {
                State = SessionState.AsleepIdle,
                SleepReason = "quota",
                WakeAtUtc = quota.ResetsAtUtc,
                LastDetail = quota.LimitingWindow is not null
                    ? string.Concat("Quota rejected (", quota.LimitingWindow, ")")
                    : "Quota rejected",
            },
            AgentProcessEvent proc => ApplyProcessEvent(updated, proc),
            InteractionRequestedEvent requested => updated with
            {
                PendingInteractions = AddPendingInteraction(updated.PendingInteractions, requested, updatedAt),
            },
            InteractionResolvedEvent resolved => updated with
            {
                PendingInteractions = RemovePendingInteraction(updated.PendingInteractions, resolved.InteractionId),
            },
            SendAdmittedEvent admitted when !string.IsNullOrEmpty(admitted.SendKey) => updated with
            {
                AdmittedSendKeys = AddSendKey(updated.AdmittedSendKeys, admitted.SendKey, maxAdmittedSendKeys),
            },
            NoticeEvent notice => updated with { LastDetail = notice.Message },
            UnknownAgentEvent => updated with { UnknownEventCount = updated.UnknownEventCount + 1 },
            _ => updated,
        };

    private static SessionSnapshot ApplyProcessEvent(SessionSnapshot updated, AgentProcessEvent proc)
    {
        string? vendorSessionId = !string.IsNullOrEmpty(proc.VendorSessionId)
            ? proc.VendorSessionId
            : updated.VendorSessionId;

        ProcessIdentity? resolvedIdentity = proc.ProcessIdentity
            ?? (proc.ProcessId is long pid ? new ProcessIdentity(pid, 0) : updated.ActiveProcess);

        if (string.Equals(proc.Phase, "spawned", StringComparison.OrdinalIgnoreCase))
        {
            return updated with
            {
                VendorSessionId = vendorSessionId,
                ActiveProcess = resolvedIdentity,
                LastCumulativeProcessCostUsd = null,
            };
        }

        if (string.Equals(proc.Phase, "ready", StringComparison.OrdinalIgnoreCase)
            || string.Equals(proc.Phase, "reattached", StringComparison.OrdinalIgnoreCase))
        {
            return updated with
            {
                VendorSessionId = vendorSessionId,
                ActiveProcess = resolvedIdentity,
                ConsecutiveProcessFailures = 0,
            };
        }

        if (string.Equals(proc.Phase, "exited", StringComparison.OrdinalIgnoreCase))
        {
            int failures = proc.ExitReason switch
            {
                ProcessExitReason.NonZeroExit
                or ProcessExitReason.Crash
                or ProcessExitReason.Oom
                or ProcessExitReason.WatchdogKilled
                or ProcessExitReason.LeaseExpired
                or ProcessExitReason.HolderLost
                or ProcessExitReason.MemoryLimitExceeded
                or ProcessExitReason.OutputLimitExceeded => updated.ConsecutiveProcessFailures + 1,
                ProcessExitReason.Normal or ProcessExitReason.Signaled => 0,
                _ => updated.ConsecutiveProcessFailures,
            };

            return updated with
            {
                VendorSessionId = vendorSessionId,
                ActiveProcess = null,
                ConsecutiveProcessFailures = failures,
                LastDetail = string.Concat("Process exited (", proc.ExitReason.ToString(), ")"),
            };
        }

        return updated with { VendorSessionId = vendorSessionId };
    }

    private static SessionSnapshot ApplyUsage(
        SessionSnapshot state,
        UsageObservedEvent usage,
        bool treatProcessCostAsCumulative)
    {
        decimal costDelta = 0m;
        decimal? lastCumulative = state.LastCumulativeProcessCostUsd;

        if (usage.EstimatedCostUsd is decimal reportedCost)
        {
            if (treatProcessCostAsCumulative && usage.IsTurnTotal)
            {
                costDelta = lastCumulative is decimal prev && reportedCost >= prev
                    ? reportedCost - prev
                    : reportedCost;
                lastCumulative = reportedCost;
            }
            else
            {
                costDelta = reportedCost;
            }
        }

        return state with
        {
            TotalInputTokens = state.TotalInputTokens + usage.InputTokens,
            TotalOutputTokens = state.TotalOutputTokens + usage.OutputTokens,
            TotalCacheReadTokens = state.TotalCacheReadTokens + usage.CacheReadTokens,
            TotalCacheWrite5mTokens = state.TotalCacheWrite5mTokens + usage.CacheWrite5mTokens,
            TotalCacheWrite1hTokens = state.TotalCacheWrite1hTokens + usage.CacheWrite1hTokens,
            TotalCacheWriteTokens = state.TotalCacheWriteTokens + usage.CacheWrite5mTokens + usage.CacheWrite1hTokens,
            TotalSpentUsd = state.TotalSpentUsd + costDelta,
            LastCumulativeProcessCostUsd = lastCumulative,
            LastCacheReadRatio = usage.CacheReadRatio,
        };
    }

    /// <summary>
    /// Replays a sequence of events starting from <paramref name="initial"/>.
    /// </summary>
    /// <param name="initial">The starting snapshot.</param>
    /// <param name="events">The ordered events to apply.</param>
    /// <returns>The resulting immutable session snapshot.</returns>
    public static SessionSnapshot Replay(SessionSnapshot initial, IEnumerable<AgentEvent> events) =>
        Replay(initial, events, treatProcessCostAsCumulative: false, DefaultMaxAdmittedSendKeys);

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
        int maxAdmittedSendKeys = DefaultMaxAdmittedSendKeys)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(events);

        SessionSnapshot current = initial;
        foreach (AgentEvent evt in events)
        {
            current = Apply(current, evt, treatProcessCostAsCumulative, maxAdmittedSendKeys);
        }

        return current;
    }

    private static SessionSnapshot ApplyCompletedTurn(SessionSnapshot state, TurnEvent turn)
    {
        string? activeTurnId = string.Equals(state.ActiveTurnId, turn.TurnId, StringComparison.Ordinal)
            ? null
            : state.ActiveTurnId;

        SessionState nextState = state.State;
        string? sleepReason = state.SleepReason;
        DateTimeOffset? wakeAtUtc = state.WakeAtUtc;

        if (turn.Outcome == TurnOutcome.QuotaLimit)
        {
            nextState = SessionState.AsleepIdle;
            sleepReason = "quota";
            wakeAtUtc = turn.QuotaResetAtUtc ?? state.WakeAtUtc;
        }
        else if (turn.Outcome == TurnOutcome.Yielded)
        {
            if (state.PendingInteractions.Count > 0)
            {
                nextState = SessionState.WaitingExternal;
            }
        }
        else if (state.State == SessionState.RunningTurn)
        {
            nextState = state.PendingInteractions.Count > 0
                ? SessionState.WaitingExternal
                : SessionState.WarmIdle;
            sleepReason = null;
            wakeAtUtc = null;
        }

        return state with
        {
            ActiveTurnId = activeTurnId,
            CompletedTurns = state.CompletedTurns + 1,
            State = nextState,
            SleepReason = sleepReason,
            WakeAtUtc = wakeAtUtc,
            LastDetail = turn.StopReason ?? state.LastDetail,
        };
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

    private static Dictionary<string, PendingInteraction> RemovePendingInteraction(
        IReadOnlyDictionary<string, PendingInteraction> existing,
        string interactionId)
    {
        if (!existing.ContainsKey(interactionId))
        {
            return existing is Dictionary<string, PendingInteraction> dict
                ? dict
                : CopyDictionary(existing);
        }

        Dictionary<string, PendingInteraction> copy = new(Math.Max(0, existing.Count - 1), StringComparer.Ordinal);
        foreach (KeyValuePair<string, PendingInteraction> kvp in existing)
        {
            if (!string.Equals(kvp.Key, interactionId, StringComparison.Ordinal))
            {
                copy[kvp.Key] = kvp.Value;
            }
        }

        return copy;
    }

    private static Dictionary<string, PendingInteraction> CopyDictionary(
        IReadOnlyDictionary<string, PendingInteraction> source)
    {
        Dictionary<string, PendingInteraction> copy = new(source.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, PendingInteraction> kvp in source)
        {
            copy[kvp.Key] = kvp.Value;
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
        foreach (string key in existing)
        {
            if (index++ >= skip)
            {
                copy.Add(key);
            }
        }

        if (newKey is not null)
        {
            copy.Add(newKey);
        }

        return copy;
    }
}
