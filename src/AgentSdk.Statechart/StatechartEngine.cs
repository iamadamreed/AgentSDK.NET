namespace AgentSdk.Statechart;

/// <summary>
/// Default pure, deterministic implementation of <see cref="IStatechartEngine"/>.
/// Supports hierarchical compound states, parallel regions with join completion,
/// shallow/deep history pseudo-states, global park/resume, and declarative plus custom guards.
/// </summary>
/// <remarks>
/// <para>
/// <b>Pure microstep semantics:</b> <see cref="Step"/> evaluates
/// <c>(State, Input) -&gt; (NextState, Effects)</c> with zero side effects, returning immutable
/// <see cref="MachineState"/> snapshots without mutating inputs or executing emitted effects.
/// </para>
/// <para>
/// <b>Hierarchy and join completion:</b> transitions match innermost active ancestors first, exit
/// only descendants beneath the lowest common ancestor (LCA), and then run automatic parallel join
/// completion microsteps (<c>@done.&lt;parallelId&gt;</c>, falling back to <c>done</c>).
/// </para>
/// <para>
/// <b>History restoration:</b> exiting a compound/parallel region records each ancestor's direct
/// child in <see cref="MachineState.ShallowHistory"/> and exited leaf set in
/// <see cref="MachineState.DeepHistory"/> (stopping at the LCA). Re-entering a deep history node
/// restores exact leaf IDs; re-entering a shallow history node recursively enters the saved direct
/// child. Global park/resume persists and restores the exact active leaf set via deep history.
/// </para>
/// </remarks>
public sealed class StatechartEngine : IStatechartEngine
{
    private readonly Dictionary<string, Func<MachineContext, MachineInput, bool>> _customGuards;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatechartEngine"/> class.
    /// </summary>
    /// <param name="customGuards">Optional dictionary of named custom guard predicates.</param>
    public StatechartEngine(
        IReadOnlyDictionary<string, Func<MachineContext, MachineInput, bool>>? customGuards = null)
    {
        _customGuards = customGuards is null
            ? new Dictionary<string, Func<MachineContext, MachineInput, bool>>(StringComparer.Ordinal)
            : new Dictionary<string, Func<MachineContext, MachineInput, bool>>(customGuards, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public MachineState CreateInitialState(
        MachineDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var shallowHistory = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var deepHistory = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

        HashSet<string> initialLeaves = ResolveEntryLeaves(
            definition,
            definition.InitialStateId,
            shallowHistory,
            deepHistory);

        var context = new MachineContext
        {
            RemainingBudgetUsd = initialBudgetUsd,
            Variables = initialVariables is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(initialVariables, StringComparer.Ordinal),
        };

        return new MachineState
        {
            ActiveLeafIds = initialLeaves,
            ShallowHistory = shallowHistory,
            DeepHistory = deepHistory,
            Context = context,
            IsCompleted = ComputeIsCompleted(definition, initialLeaves, parkedFromStateId: null),
            ParkedFromStateId = null,
            DefinitionId = definition.Id,
            DefinitionVersion = definition.Version,
            StateHash = definition.ComputeHash(),
        };
    }

    /// <inheritdoc />
    public MachineTransitionResult Step(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentState);
        ArgumentNullException.ThrowIfNull(input);

        string? compatibilityError = ValidateStateCompatibility(definition, currentState);
        if (compatibilityError is not null)
        {
            return Reject(currentState, compatibilityError);
        }

        if (currentState.IsCompleted)
        {
            return Reject(currentState, "Machine is already completed.");
        }

        MachineTransitionResult? globalResult = TryHandleGlobalEvent(definition, currentState, input);
        if (globalResult is not null)
        {
            return globalResult;
        }

        var candidateContext = ApplyInputPreMerge(currentState.Context, input);
        List<TransitionCandidateGroup> matchedGroups = FindMatchedTransitionGroups(
            definition,
            currentState.ActiveLeafIds,
            input.EventName);

        if (matchedGroups.Count == 0)
        {
            if (!string.IsNullOrEmpty(definition.GlobalClockEvent) &&
                string.Equals(input.EventName, definition.GlobalClockEvent, StringComparison.Ordinal))
            {
                return HandleGlobalClockTick(currentState, input);
            }

            string activeSummary = string.Join(", ", currentState.ActiveLeafIds.Order(StringComparer.Ordinal));
            return Reject(
                currentState,
                $"No transition for event '{input.EventName}' from active state(s) [{activeSummary}].");
        }

        (List<TransitionDefinition> selectedTransitions, string? firstGuardError) =
            SelectAcceptedTransitions(matchedGroups, candidateContext, input);

        if (selectedTransitions.Count == 0)
        {
            return Reject(currentState, firstGuardError ?? $"Guard rejected event '{input.EventName}'.");
        }

        return ExecuteSelectedTransitions(
            definition,
            currentState,
            candidateContext,
            input,
            selectedTransitions);
    }

    private MachineTransitionResult? TryHandleGlobalEvent(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input)
    {
        if (!string.IsNullOrEmpty(definition.GlobalAbortEvent) &&
            string.Equals(input.EventName, definition.GlobalAbortEvent, StringComparison.Ordinal))
        {
            return HandleGlobalAbort(definition, currentState);
        }

        if (!string.IsNullOrEmpty(definition.GlobalEscalateEvent) &&
            string.Equals(input.EventName, definition.GlobalEscalateEvent, StringComparison.Ordinal))
        {
            return HandleGlobalEscalate(definition, currentState);
        }

        if (!string.IsNullOrEmpty(definition.GlobalResumeEvent) &&
            string.Equals(input.EventName, definition.GlobalResumeEvent, StringComparison.Ordinal))
        {
            return HandleGlobalResume(definition, currentState, input);
        }

        if (currentState.ParkedFromStateId is not null)
        {
            if (!string.IsNullOrEmpty(definition.GlobalClockEvent) &&
                string.Equals(input.EventName, definition.GlobalClockEvent, StringComparison.Ordinal))
            {
                return HandleGlobalClockTick(currentState, input);
            }

            return Reject(
                currentState,
                $"Machine is parked from '{currentState.ParkedFromStateId}'; send '{definition.GlobalResumeEvent ?? "RESUME"}' to resume.");
        }

        if (!string.IsNullOrEmpty(definition.GlobalParkEvent) &&
            string.Equals(input.EventName, definition.GlobalParkEvent, StringComparison.Ordinal))
        {
            return HandleGlobalPark(definition, currentState);
        }

        return null;
    }

    private static string? ValidateStateCompatibility(MachineDefinition definition, MachineState state)
    {
        if (!string.Equals(state.DefinitionId, definition.Id, StringComparison.Ordinal))
        {
            return $"State DefinitionId '{state.DefinitionId ?? "(null)"}' does not match definition '{definition.Id}'.";
        }

        if (!string.Equals(state.DefinitionVersion, definition.Version, StringComparison.Ordinal))
        {
            return $"State DefinitionVersion '{state.DefinitionVersion ?? "(null)"}' does not match definition version '{definition.Version}'.";
        }

        string expectedHash = definition.ComputeHash();
        if (!string.Equals(state.StateHash, expectedHash, StringComparison.Ordinal))
        {
            return $"State hash '{state.StateHash ?? "(null)"}' does not match definition hash '{expectedHash}'.";
        }

        return null;
    }

    private (List<TransitionDefinition> Selected, string? FirstError) SelectAcceptedTransitions(
        List<TransitionCandidateGroup> matchedGroups,
        MachineContext candidateContext,
        MachineInput input)
    {
        List<TransitionDefinition> selectedTransitions = [];
        string? firstGuardError = null;

        foreach (TransitionCandidateGroup group in matchedGroups)
        {
            foreach (TransitionDefinition candidate in group.Transitions)
            {
                string? error = EvaluateGuard(candidate, candidateContext, input);
                if (error is null)
                {
                    selectedTransitions.Add(candidate);
                    break;
                }

                firstGuardError ??= error;
            }
        }

        return (selectedTransitions, firstGuardError);
    }

    private MachineTransitionResult ExecuteSelectedTransitions(
        MachineDefinition definition,
        MachineState currentState,
        MachineContext candidateContext,
        MachineInput input,
        List<TransitionDefinition> selectedTransitions)
    {
        var nextLeaves = new HashSet<string>(currentState.ActiveLeafIds, StringComparer.Ordinal);
        var nextShallow = CloneHistory(currentState.ShallowHistory);
        var nextDeep = CloneHistory(currentState.DeepHistory);
        var nextContext = candidateContext;
        var emittedEffects = new List<MachineEffect>();

        if (input.CostSpentUsd is { } inputCost && inputCost != 0m)
        {
            nextContext = nextContext with
            {
                RemainingBudgetUsd = nextContext.RemainingBudgetUsd - inputCost,
            };
        }

        foreach (TransitionDefinition transition in selectedTransitions)
        {
            ApplySingleTransition(
                definition,
                transition,
                nextLeaves,
                nextShallow,
                nextDeep,
                ref nextContext,
                emittedEffects);
        }

        RunParallelAutoCompletions(
            definition,
            nextLeaves,
            nextShallow,
            nextDeep,
            ref nextContext,
            emittedEffects);

        var nextState = new MachineState
        {
            ActiveLeafIds = nextLeaves,
            ShallowHistory = nextShallow,
            DeepHistory = nextDeep,
            Context = nextContext,
            IsCompleted = ComputeIsCompleted(definition, nextLeaves, parkedFromStateId: null),
            ParkedFromStateId = null,
            DefinitionId = definition.Id,
            DefinitionVersion = definition.Version,
            StateHash = currentState.StateHash,
        };

        return new MachineTransitionResult(nextState, emittedEffects);
    }

    /// <inheritdoc />
    public ChoiceEvaluationResult EvaluateChoice(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentState);
        ArgumentNullException.ThrowIfNull(input);

        IReadOnlyList<string> legalEvents = GetLegalEvents(definition, currentState);
        MachineTransitionResult stepResult = Step(definition, currentState, input);

        if (stepResult.WasRejected)
        {
            return new ChoiceEvaluationResult(
                Accepted: false,
                NextStateId: null,
                GuardError: stepResult.RejectionReason,
                LegalEvents: legalEvents);
        }

        string nextStateId = stepResult.NextState.ParkedFromStateId is not null &&
                             definition.States.ContainsKey("Parked")
            ? "Parked"
            : SummarizeActiveState(definition, stepResult.NextState.ActiveLeafIds);

        return new ChoiceEvaluationResult(
            Accepted: true,
            NextStateId: nextStateId,
            GuardError: null,
            LegalEvents: legalEvents);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetLegalEvents(
        MachineDefinition definition,
        MachineState currentState)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentState);

        if (currentState.IsCompleted)
        {
            return [];
        }

        if (currentState.ParkedFromStateId is not null)
        {
            return string.IsNullOrEmpty(definition.GlobalResumeEvent)
                ? []
                : [definition.GlobalResumeEvent];
        }

        var enabledEvents = new SortedSet<string>(StringComparer.Ordinal);
        HashSet<string> candidateEvents = CollectCandidateEvents(definition, currentState.ActiveLeafIds);

        foreach (string eventName in candidateEvents)
        {
            if (IsEventEnabled(definition, currentState, eventName))
            {
                enabledEvents.Add(eventName);
            }
        }

        if (!string.IsNullOrEmpty(definition.GlobalParkEvent))
        {
            enabledEvents.Add(definition.GlobalParkEvent);
        }

        return [.. enabledEvents];
    }

    private static HashSet<string> CollectCandidateEvents(
        MachineDefinition definition,
        IReadOnlySet<string> activeLeafIds)
    {
        var candidateEvents = new HashSet<string>(StringComparer.Ordinal);
        foreach (string leafId in activeLeafIds)
        {
            foreach (string ancestorId in GetAncestorChain(definition, leafId))
            {
                for (int i = 0; i < definition.Transitions.Count; i++)
                {
                    TransitionDefinition t = definition.Transitions[i];
                    if (string.Equals(t.SourceStateId, ancestorId, StringComparison.Ordinal) &&
                        !IsInternalDoneEvent(t.EventName))
                    {
                        candidateEvents.Add(t.EventName);
                    }
                }
            }
        }

        return candidateEvents;
    }

    private bool IsEventEnabled(
        MachineDefinition definition,
        MachineState currentState,
        string eventName)
    {
        List<TransitionCandidateGroup> groups = FindMatchedTransitionGroups(
            definition,
            currentState.ActiveLeafIds,
            eventName);

        var probeInput = new MachineInput(eventName);
        foreach (TransitionCandidateGroup group in groups)
        {
            foreach (TransitionDefinition candidate in group.Transitions)
            {
                if (EvaluateGuard(candidate, currentState.Context, probeInput) is null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static HashSet<string> ResolveEntryLeaves(
        MachineDefinition definition,
        string stateId,
        IReadOnlyDictionary<string, IReadOnlySet<string>> shallowHistory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> deepHistory)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        ResolveEntryLeavesRecursive(definition, stateId, shallowHistory, deepHistory, result, visiting);
        return result;
    }

    internal static bool IsDescendantOrSelf(
        MachineDefinition definition,
        string stateId,
        string ancestorId)
    {
        string? current = stateId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (current is not null && seen.Add(current))
        {
            if (string.Equals(current, ancestorId, StringComparison.Ordinal))
            {
                return true;
            }

            if (!definition.States.TryGetValue(current, out StateNode? node))
            {
                break;
            }

            current = node.ParentId;
        }

        return false;
    }

    internal static List<string> GetAncestorChain(MachineDefinition definition, string stateId)
    {
        var chain = new List<string>();
        string? current = stateId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (current is not null && seen.Add(current))
        {
            chain.Add(current);
            if (!definition.States.TryGetValue(current, out StateNode? node))
            {
                break;
            }

            current = node.ParentId;
        }

        return chain;
    }

    internal static string GetEffectiveRetryKey(TransitionDefinition transition) =>
        transition.Guard?.RetryCounterKey
        ?? transition.IncrementRetryKey
        ?? $"{transition.SourceStateId}->{transition.TargetStateId}:{transition.EventName}";

    internal static bool IsInternalDoneEvent(string eventName) =>
        eventName.StartsWith("@done.", StringComparison.Ordinal);

    internal static string SummarizeActiveState(
        MachineDefinition definition,
        IReadOnlySet<string> activeLeaves)
    {
        if (activeLeaves.Count == 0)
        {
            return string.Empty;
        }

        if (activeLeaves.Count == 1)
        {
            return activeLeaves.First();
        }

        string? commonAncestor = FindDeepestCommonAncestor(definition, activeLeaves);
        if (commonAncestor is not null)
        {
            return commonAncestor;
        }

        return string.Join(",", activeLeaves.Order(StringComparer.Ordinal));
    }

    private static MachineTransitionResult HandleGlobalPark(
        MachineDefinition definition,
        MachineState currentState)
    {
        var nextShallow = CloneHistory(currentState.ShallowHistory);
        var nextDeep = CloneHistory(currentState.DeepHistory);

        RecordHistoryForAncestors(
            definition,
            currentState.ActiveLeafIds,
            stopAtAncestor: null,
            nextShallow,
            nextDeep);

        string parkedFromId = SummarizeActiveState(definition, currentState.ActiveLeafIds);
        nextDeep[parkedFromId] = new HashSet<string>(currentState.ActiveLeafIds, StringComparer.Ordinal);

        if (definition.States.TryGetValue(parkedFromId, out StateNode? parkedNode) &&
            parkedNode.ChildIds.Count > 0)
        {
            var directChildren = new HashSet<string>(StringComparer.Ordinal);
            foreach (string leaf in currentState.ActiveLeafIds)
            {
                string? directChild = FindDirectChildContaining(definition, parkedFromId, leaf);
                if (directChild is not null)
                {
                    directChildren.Add(directChild);
                }
            }

            if (directChildren.Count > 0)
            {
                nextShallow[parkedFromId] = directChildren;
            }
        }
        else
        {
            nextShallow[parkedFromId] = new HashSet<string>(currentState.ActiveLeafIds, StringComparer.Ordinal);
        }

        HashSet<string> nextLeaves = definition.States.ContainsKey("Parked")
            ? ResolveEntryLeaves(definition, "Parked", nextShallow, nextDeep)
            : new HashSet<string>(currentState.ActiveLeafIds, StringComparer.Ordinal);

        var nextState = currentState with
        {
            ActiveLeafIds = nextLeaves,
            ShallowHistory = nextShallow,
            DeepHistory = nextDeep,
            IsCompleted = false,
            ParkedFromStateId = parkedFromId,
        };

        return new MachineTransitionResult(
            nextState,
            [new ParkForHumanEffect("Global park requested.", parkedFromId)]);
    }

    private static MachineTransitionResult HandleGlobalAbort(
        MachineDefinition definition,
        MachineState currentState)
    {
        string fromStateId = currentState.ParkedFromStateId
            ?? SummarizeActiveState(definition, currentState.ActiveLeafIds);

        string targetId = definition.States.ContainsKey("Aborted")
            ? "Aborted"
            : definition.States.ContainsKey("Escalated")
                ? "Escalated"
                : "Aborted";

        HashSet<string> nextLeaves = definition.States.ContainsKey(targetId)
            ? ResolveEntryLeaves(definition, targetId, currentState.ShallowHistory, currentState.DeepHistory)
            : new HashSet<string>(StringComparer.Ordinal) { targetId };

        MachineState nextState = currentState with
        {
            ActiveLeafIds = nextLeaves,
            IsCompleted = true,
            ParkedFromStateId = null,
        };

        return new MachineTransitionResult(
            nextState,
            [new CompleteRunEffect("aborted", targetId)]);
    }

    private static MachineTransitionResult HandleGlobalEscalate(
        MachineDefinition definition,
        MachineState currentState)
    {
        string fromStateId = currentState.ParkedFromStateId
            ?? SummarizeActiveState(definition, currentState.ActiveLeafIds);

        const string targetId = "Escalated";
        HashSet<string> nextLeaves = definition.States.ContainsKey(targetId)
            ? ResolveEntryLeaves(definition, targetId, currentState.ShallowHistory, currentState.DeepHistory)
            : new HashSet<string>(StringComparer.Ordinal) { targetId };

        MachineState nextState = currentState with
        {
            ActiveLeafIds = nextLeaves,
            IsCompleted = true,
            ParkedFromStateId = null,
        };

        return new MachineTransitionResult(
            nextState,
            [new EscalateEffect("Global escalation requested.", fromStateId)]);
    }

    private static MachineTransitionResult HandleGlobalClockTick(
        MachineState currentState,
        MachineInput input)
    {
        Dictionary<string, string> nextVars = new(currentState.Context.Variables, StringComparer.Ordinal);
        int tick = nextVars.TryGetValue("clock_tick", out string? rawTick)
            && int.TryParse(rawTick, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            ? parsed + 1
            : 1;
        nextVars["clock_tick"] = tick.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(input.PayloadJson))
        {
            nextVars["last_clock_at"] = input.PayloadJson;
        }

        MachineState nextState = currentState with
        {
            Context = currentState.Context with { Variables = nextVars },
        };

        return new MachineTransitionResult(nextState, []);
    }

    private MachineTransitionResult HandleGlobalResume(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input)
    {
        if (currentState.ParkedFromStateId is null)
        {
            return Reject(currentState, "Machine is not parked.");
        }

        string parkedFrom = currentState.ParkedFromStateId;
        MachineContext nextContext = ApplyInputPreMerge(currentState.Context, input);

        string? guardError = EvaluateGlobalResumeGuard(definition, parkedFrom, nextContext, input);
        if (guardError is not null)
        {
            return Reject(currentState, guardError);
        }

        HashSet<string>? restoredLeaves = ResolveResumedLeaves(definition, currentState, parkedFrom);
        if (restoredLeaves is null)
        {
            return Reject(
                currentState,
                $"Cannot resume: no saved history found for '{parkedFrom}'.");
        }

        if (input.CostSpentUsd is { } inputCost && inputCost != 0m)
        {
            nextContext = nextContext with
            {
                RemainingBudgetUsd = nextContext.RemainingBudgetUsd - inputCost,
            };
        }

        var nextState = currentState with
        {
            ActiveLeafIds = restoredLeaves,
            Context = nextContext,
            IsCompleted = ComputeIsCompleted(definition, restoredLeaves, parkedFromStateId: null),
            ParkedFromStateId = null,
        };

        return new MachineTransitionResult(nextState, []);
    }

    private string? EvaluateGlobalResumeGuard(
        MachineDefinition definition,
        string parkedFrom,
        MachineContext nextContext,
        MachineInput input)
    {
        if (definition.GlobalResumeGuard is null)
        {
            return null;
        }

        TransitionDefinition synthetic = new()
        {
            EventName = input.EventName,
            SourceStateId = "Parked",
            TargetStateId = parkedFrom,
            Guard = definition.GlobalResumeGuard,
        };

        return EvaluateGuard(synthetic, nextContext, input);
    }

    private static HashSet<string>? ResolveResumedLeaves(
        MachineDefinition definition,
        MachineState currentState,
        string parkedFrom)
    {
        if (currentState.DeepHistory.TryGetValue(parkedFrom, out IReadOnlySet<string>? savedLeaves) &&
            savedLeaves.Count > 0)
        {
            return new HashSet<string>(savedLeaves, StringComparer.Ordinal);
        }

        return definition.States.ContainsKey(parkedFrom)
            ? ResolveEntryLeaves(definition, parkedFrom, currentState.ShallowHistory, currentState.DeepHistory)
            : null;
    }

    private static void ResolveEntryLeavesRecursive(
        MachineDefinition definition,
        string stateId,
        IReadOnlyDictionary<string, IReadOnlySet<string>> shallowHistory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> deepHistory,
        HashSet<string> result,
        HashSet<string> visiting)
    {
        if (!visiting.Add(stateId))
        {
            return;
        }

        if (!definition.States.TryGetValue(stateId, out StateNode? node))
        {
            result.Add(stateId);
            visiting.Remove(stateId);
            return;
        }

        switch (node.Kind)
        {
            case StateNodeKind.Atomic:
            case StateNodeKind.Final:
                result.Add(node.Id);
                break;

            case StateNodeKind.Compound:
                string? childId = node.InitialChildId ?? (node.ChildIds.Count > 0 ? node.ChildIds[0] : null);
                if (childId is not null)
                {
                    ResolveEntryLeavesRecursive(definition, childId, shallowHistory, deepHistory, result, visiting);
                }
                else
                {
                    result.Add(node.Id);
                }

                break;

            case StateNodeKind.Parallel:
                if (node.ChildIds.Count == 0)
                {
                    result.Add(node.Id);
                }
                else
                {
                    foreach (string regionId in node.ChildIds)
                    {
                        ResolveEntryLeavesRecursive(definition, regionId, shallowHistory, deepHistory, result, visiting);
                    }
                }

                break;

            case StateNodeKind.ShallowHistory:
                ResolveHistoryNode(definition, node, isDeep: false, shallowHistory, deepHistory, result, visiting);
                break;

            case StateNodeKind.DeepHistory:
                ResolveHistoryNode(definition, node, isDeep: true, shallowHistory, deepHistory, result, visiting);
                break;
        }

        visiting.Remove(stateId);
    }

    private static void ResolveHistoryNode(
        MachineDefinition definition,
        StateNode node,
        bool isDeep,
        IReadOnlyDictionary<string, IReadOnlySet<string>> shallowHistory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> deepHistory,
        HashSet<string> result,
        HashSet<string> visiting)
    {
        IReadOnlyDictionary<string, IReadOnlySet<string>> map = isDeep ? deepHistory : shallowHistory;
        if (node.ParentId is not null &&
            map.TryGetValue(node.ParentId, out IReadOnlySet<string>? targets) &&
            targets.Count > 0)
        {
            // Deep history restores exact saved leaves; shallow history re-enters each saved direct child.
            foreach (string target in targets)
            {
                if (isDeep)
                {
                    result.Add(target);
                }
                else
                {
                    ResolveEntryLeavesRecursive(definition, target, shallowHistory, deepHistory, result, visiting);
                }
            }

            return;
        }

        string? fallback = node.InitialChildId;
        if (fallback is null &&
            node.ParentId is not null &&
            definition.States.TryGetValue(node.ParentId, out StateNode? parentNode))
        {
            fallback = parentNode.InitialChildId;
        }

        if (fallback is not null)
        {
            ResolveEntryLeavesRecursive(definition, fallback, shallowHistory, deepHistory, result, visiting);
        }
        else
        {
            result.Add(node.Id);
        }
    }

    private static List<TransitionCandidateGroup> FindMatchedTransitionGroups(
        MachineDefinition definition,
        IReadOnlySet<string> activeLeafIds,
        string eventName)
    {
        var winningSources = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<TransitionCandidateGroup>();
        var orderedLeaves = activeLeafIds.Order(StringComparer.Ordinal);

        foreach (string leafId in orderedLeaves)
        {
            foreach (string ancestorId in GetAncestorChain(definition, leafId))
            {
                List<TransitionDefinition>? matching = null;
                for (int i = 0; i < definition.Transitions.Count; i++)
                {
                    TransitionDefinition t = definition.Transitions[i];
                    if (string.Equals(t.SourceStateId, ancestorId, StringComparison.Ordinal) &&
                        string.Equals(t.EventName, eventName, StringComparison.Ordinal))
                    {
                        matching ??= [];
                        matching.Add(t);
                    }
                }

                if (matching is not null)
                {
                    if (winningSources.Add(ancestorId))
                    {
                        groups.Add(new TransitionCandidateGroup(ancestorId, matching));
                    }

                    break;
                }
            }
        }

        return groups;
    }

    private static void ApplySingleTransition(
        MachineDefinition definition,
        TransitionDefinition transition,
        HashSet<string> activeLeaves,
        Dictionary<string, IReadOnlySet<string>> shallowHistory,
        Dictionary<string, IReadOnlySet<string>> deepHistory,
        ref MachineContext context,
        List<MachineEffect> emittedEffects)
    {
        string? lca = FindLowestCommonAncestor(definition, transition.SourceStateId, transition.TargetStateId);
        string exitRoot = FindExitRoot(definition, transition.SourceStateId, lca);

        var exitedLeaves = new HashSet<string>(StringComparer.Ordinal);
        foreach (string leaf in activeLeaves)
        {
            if (IsDescendantOrSelf(definition, leaf, exitRoot))
            {
                exitedLeaves.Add(leaf);
            }
        }

        if (exitedLeaves.Count == 0 && activeLeaves.Contains(transition.SourceStateId))
        {
            exitedLeaves.Add(transition.SourceStateId);
        }

        // Record shallow/deep history only for ancestors strictly below the LCA.
        RecordHistoryForAncestors(definition, exitedLeaves, lca, shallowHistory, deepHistory);

        foreach (string exited in exitedLeaves)
        {
            activeLeaves.Remove(exited);
        }

        HashSet<string> enteredLeaves = ResolveEntryLeaves(
            definition,
            transition.TargetStateId,
            shallowHistory,
            deepHistory);

        foreach (string entered in enteredLeaves)
        {
            activeLeaves.Add(entered);
        }

        context = ApplyTransitionContextUpdates(context, transition);

        if (transition.Effects.Count > 0)
        {
            emittedEffects.AddRange(transition.Effects);
        }
    }

    private void RunParallelAutoCompletions(
        MachineDefinition definition,
        HashSet<string> activeLeaves,
        Dictionary<string, IReadOnlySet<string>> shallowHistory,
        Dictionary<string, IReadOnlySet<string>> deepHistory,
        ref MachineContext context,
        List<MachineEffect> emittedEffects)
    {
        int maxIterations = Math.Max(definition.States.Count, 1);
        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            bool firedAny = false;

            foreach (StateNode node in definition.States.Values.OrderBy(static s => s.Id, StringComparer.Ordinal))
            {
                if (node.Kind != StateNodeKind.Parallel || node.ChildIds.Count == 0)
                {
                    continue;
                }

                if (!IsParallelNodeComplete(definition, node, activeLeaves))
                {
                    continue;
                }

                TransitionDefinition? completion = FindParallelCompletionTransition(definition, node.Id, context);
                if (completion is null)
                {
                    continue;
                }

                ApplySingleTransition(
                    definition,
                    completion,
                    activeLeaves,
                    shallowHistory,
                    deepHistory,
                    ref context,
                    emittedEffects);

                firedAny = true;
                break;
            }

            if (!firedAny)
            {
                break;
            }
        }
    }

    private TransitionDefinition? FindParallelCompletionTransition(
        MachineDefinition definition,
        string parallelId,
        MachineContext context)
    {
        string qualifiedEvent = $"@done.{parallelId}";

        TransitionDefinition? firstQualified = FindAcceptedTransition(definition, parallelId, qualifiedEvent, context);
        if (firstQualified is not null)
        {
            return firstQualified;
        }

        return FindAcceptedTransition(definition, parallelId, "done", context);
    }

    private TransitionDefinition? FindAcceptedTransition(
        MachineDefinition definition,
        string sourceStateId,
        string eventName,
        MachineContext context)
    {
        var probe = new MachineInput(eventName);
        for (int i = 0; i < definition.Transitions.Count; i++)
        {
            TransitionDefinition t = definition.Transitions[i];
            if (string.Equals(t.SourceStateId, sourceStateId, StringComparison.Ordinal) &&
                string.Equals(t.EventName, eventName, StringComparison.Ordinal) &&
                EvaluateGuard(t, context, probe) is null)
            {
                return t;
            }
        }

        return null;
    }

    private static bool IsParallelNodeComplete(
        MachineDefinition definition,
        StateNode parallelNode,
        IReadOnlySet<string> activeLeaves)
    {
        bool hasActiveLeaf = false;
        foreach (string leaf in activeLeaves)
        {
            if (IsDescendantOrSelf(definition, leaf, parallelNode.Id))
            {
                hasActiveLeaf = true;
                break;
            }
        }

        if (!hasActiveLeaf)
        {
            return false;
        }

        foreach (string childId in parallelNode.ChildIds)
        {
            if (!IsRegionComplete(definition, childId, activeLeaves))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRegionComplete(
        MachineDefinition definition,
        string regionId,
        IReadOnlySet<string> activeLeaves)
    {
        if (!definition.States.TryGetValue(regionId, out StateNode? regionNode))
        {
            return false;
        }

        if (regionNode.Kind == StateNodeKind.Final)
        {
            return activeLeaves.Contains(regionNode.Id);
        }

        if (regionNode.Kind == StateNodeKind.Parallel)
        {
            return IsParallelNodeComplete(definition, regionNode, activeLeaves);
        }

        if (regionNode.Kind == StateNodeKind.Compound)
        {
            bool anyLeafInRegion = false;
            foreach (string leaf in activeLeaves)
            {
                if (!IsDescendantOrSelf(definition, leaf, regionNode.Id))
                {
                    continue;
                }

                anyLeafInRegion = true;
                if (!definition.States.TryGetValue(leaf, out StateNode? leafNode) ||
                    leafNode.Kind != StateNodeKind.Final)
                {
                    return false;
                }
            }

            return anyLeafInRegion;
        }

        return false;
    }

    private string? EvaluateGuard(
        TransitionDefinition transition,
        MachineContext context,
        MachineInput input)
    {
        TransitionGuardSpec? guard = transition.Guard;
        if (guard is null)
        {
            return null;
        }

        if (guard.MaxRetries is { } maxRetries)
        {
            string retryKey = GetEffectiveRetryKey(transition);
            int currentRetry = context.RetryCounts.GetValueOrDefault(retryKey, 0);
            if (currentRetry >= maxRetries)
            {
                return $"Retry limit reached for '{retryKey}' ({currentRetry.ToString(System.Globalization.CultureInfo.InvariantCulture)}/{maxRetries.ToString(System.Globalization.CultureInfo.InvariantCulture)}).";
            }
        }

        if (guard.MinRemainingBudgetUsd is { } minBudget &&
            context.RemainingBudgetUsd < minBudget)
        {
            return $"Insufficient budget: remaining {context.RemainingBudgetUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} USD < required {minBudget.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} USD.";
        }

        for (int i = 0; i < guard.RequiredArtifacts.Count; i++)
        {
            string artifact = guard.RequiredArtifacts[i];
            if (!context.PresentArtifacts.Contains(artifact))
            {
                return $"Missing required artifact '{artifact}'.";
            }
        }

        for (int i = 0; i < guard.RequiredPassedGates.Count; i++)
        {
            string gate = guard.RequiredPassedGates[i];
            if (!context.PassedGates.Contains(gate))
            {
                return $"Required gate '{gate}' has not passed.";
            }
        }

        if (!string.IsNullOrEmpty(guard.CustomGuardName))
        {
            if (!_customGuards.TryGetValue(guard.CustomGuardName, out Func<MachineContext, MachineInput, bool>? predicate))
            {
                return $"Custom guard '{guard.CustomGuardName}' is not registered.";
            }

            if (!predicate(context, input))
            {
                return $"Custom guard '{guard.CustomGuardName}' returned false.";
            }
        }

        if (!string.IsNullOrWhiteSpace(guard.RequiredActorRole))
        {
            return EvaluateActorRoleGuard(guard.RequiredActorRole, context, input);
        }

        return null;
    }

    private static string? EvaluateActorRoleGuard(
        string requiredRole,
        MachineContext context,
        MachineInput input)
    {
        if (string.IsNullOrWhiteSpace(input.By))
        {
            return $"Transition requires actor role '{requiredRole}'.";
        }

        if (string.Equals(requiredRole, "owner", StringComparison.OrdinalIgnoreCase)
            && context.Variables.TryGetValue("owner", out string? owner)
            && !string.IsNullOrWhiteSpace(owner))
        {
            return string.Equals(input.By, owner, StringComparison.Ordinal)
                ? null
                : $"Actor '{input.By}' does not match owner '{owner}'.";
        }

        return string.Equals(input.By, requiredRole, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Actor '{input.By}' does not match required role '{requiredRole}'.";
    }

    private static MachineContext ApplyInputPreMerge(MachineContext context, MachineInput input)
    {
        bool addArtifacts = input.AddedArtifacts is { Count: > 0 };
        bool addGate = !string.IsNullOrEmpty(input.PassedGateName);

        if (!addArtifacts && !addGate)
        {
            return context;
        }

        HashSet<string>? nextArtifacts = null;
        if (addArtifacts)
        {
            nextArtifacts = new HashSet<string>(context.PresentArtifacts, StringComparer.Ordinal);
            foreach (string artifact in input.AddedArtifacts!)
            {
                if (!string.IsNullOrEmpty(artifact))
                {
                    nextArtifacts.Add(artifact);
                }
            }
        }

        HashSet<string>? nextGates = null;
        if (addGate)
        {
            nextGates = new HashSet<string>(context.PassedGates, StringComparer.Ordinal)
            {
                input.PassedGateName!,
            };
        }

        return context with
        {
            PresentArtifacts = nextArtifacts ?? context.PresentArtifacts,
            PassedGates = nextGates ?? context.PassedGates,
        };
    }

    private static MachineContext ApplyTransitionContextUpdates(
        MachineContext context,
        TransitionDefinition transition)
    {
        Dictionary<string, int>? nextRetries = null;
        if (!string.IsNullOrEmpty(transition.IncrementRetryKey))
        {
            nextRetries = new Dictionary<string, int>(context.RetryCounts, StringComparer.Ordinal);
            nextRetries[transition.IncrementRetryKey] =
                nextRetries.GetValueOrDefault(transition.IncrementRetryKey, 0) + 1;
        }

        HashSet<string>? nextGates = null;
        if (transition.ClearPassedGates)
        {
            nextGates = new HashSet<string>(StringComparer.Ordinal);
        }

        if (!string.IsNullOrEmpty(transition.MarkGatePassed))
        {
            nextGates ??= new HashSet<string>(context.PassedGates, StringComparer.Ordinal);
            nextGates.Add(transition.MarkGatePassed);
        }

        HashSet<string>? nextArtifacts = null;
        if (!string.IsNullOrEmpty(transition.RequiredArtifactAdded))
        {
            nextArtifacts = new HashSet<string>(context.PresentArtifacts, StringComparer.Ordinal)
            {
                transition.RequiredArtifactAdded,
            };
        }

        decimal nextBudget = transition.BudgetCostUsd is { } cost
            ? context.RemainingBudgetUsd - cost
            : context.RemainingBudgetUsd;

        if (nextRetries is null && nextGates is null && nextArtifacts is null && nextBudget == context.RemainingBudgetUsd)
        {
            return context;
        }

        return context with
        {
            RetryCounts = nextRetries ?? context.RetryCounts,
            PassedGates = nextGates ?? context.PassedGates,
            PresentArtifacts = nextArtifacts ?? context.PresentArtifacts,
            RemainingBudgetUsd = nextBudget,
        };
    }

    private static void RecordHistoryForAncestors(
        MachineDefinition definition,
        IReadOnlySet<string> exitedLeaves,
        string? stopAtAncestor,
        Dictionary<string, IReadOnlySet<string>> shallowHistory,
        Dictionary<string, IReadOnlySet<string>> deepHistory)
    {
        var deepByAncestor = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var shallowByAncestor = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (string leafId in exitedLeaves)
        {
            List<string> chain = GetAncestorChain(definition, leafId);
            for (int i = 1; i < chain.Count; i++)
            {
                string ancestorId = chain[i];
                if (stopAtAncestor is not null &&
                    string.Equals(ancestorId, stopAtAncestor, StringComparison.Ordinal))
                {
                    break;
                }

                if (!deepByAncestor.TryGetValue(ancestorId, out HashSet<string>? deepSet))
                {
                    deepSet = new HashSet<string>(StringComparer.Ordinal);
                    deepByAncestor[ancestorId] = deepSet;
                }

                deepSet.Add(leafId);

                if (!shallowByAncestor.TryGetValue(ancestorId, out HashSet<string>? shallowSet))
                {
                    shallowSet = new HashSet<string>(StringComparer.Ordinal);
                    shallowByAncestor[ancestorId] = shallowSet;
                }

                shallowSet.Add(chain[i - 1]);
            }
        }

        foreach ((string ancestorId, HashSet<string> deepSet) in deepByAncestor)
        {
            deepHistory[ancestorId] = deepSet;
        }

        foreach ((string ancestorId, HashSet<string> shallowSet) in shallowByAncestor)
        {
            shallowHistory[ancestorId] = shallowSet;
        }
    }

    private static string? FindLowestCommonAncestor(
        MachineDefinition definition,
        string sourceStateId,
        string targetStateId)
    {
        if (string.Equals(sourceStateId, targetStateId, StringComparison.Ordinal))
        {
            return definition.States.TryGetValue(sourceStateId, out StateNode? node)
                ? node.ParentId
                : null;
        }

        List<string> sourceAncestors = GetAncestorChain(definition, sourceStateId);
        List<string> targetAncestors = GetAncestorChain(definition, targetStateId);
        var targetSet = new HashSet<string>(targetAncestors, StringComparer.Ordinal);

        for (int i = 0; i < sourceAncestors.Count; i++)
        {
            if (targetSet.Contains(sourceAncestors[i]))
            {
                return sourceAncestors[i];
            }
        }

        return null;
    }

    private static string FindExitRoot(
        MachineDefinition definition,
        string sourceStateId,
        string? lca)
    {
        if (lca is null)
        {
            List<string> chain = GetAncestorChain(definition, sourceStateId);
            return chain.Count > 0 ? chain[^1] : sourceStateId;
        }

        if (string.Equals(sourceStateId, lca, StringComparison.Ordinal))
        {
            return sourceStateId;
        }

        return FindDirectChildContaining(definition, lca, sourceStateId) ?? sourceStateId;
    }

    private static string? FindDeepestCommonAncestor(
        MachineDefinition definition,
        IReadOnlySet<string> leafIds)
    {
        List<string>? common = null;
        foreach (string leafId in leafIds)
        {
            List<string> chain = GetAncestorChain(definition, leafId);
            if (common is null)
            {
                common = chain;
            }
            else
            {
                var set = new HashSet<string>(chain, StringComparer.Ordinal);
                common.RemoveAll(id => !set.Contains(id));
            }
        }

        return common is { Count: > 0 } ? common[0] : null;
    }

    private static string? FindDirectChildContaining(
        MachineDefinition definition,
        string ancestorId,
        string stateId)
    {
        List<string> chain = GetAncestorChain(definition, stateId);
        for (int i = 1; i < chain.Count; i++)
        {
            if (string.Equals(chain[i], ancestorId, StringComparison.Ordinal))
            {
                return chain[i - 1];
            }
        }

        return null;
    }

    private static Dictionary<string, IReadOnlySet<string>> CloneHistory(
        IReadOnlyDictionary<string, IReadOnlySet<string>> source)
    {
        var clone = new Dictionary<string, IReadOnlySet<string>>(source.Count, StringComparer.Ordinal);
        foreach ((string key, IReadOnlySet<string> value) in source)
        {
            clone[key] = new HashSet<string>(value, StringComparer.Ordinal);
        }

        return clone;
    }

    private static bool ComputeIsCompleted(
        MachineDefinition definition,
        HashSet<string> activeLeaves,
        string? parkedFromStateId)
    {
        if (parkedFromStateId is not null || activeLeaves.Count == 0)
        {
            return false;
        }

        foreach (string leafId in activeLeaves)
        {
            if (!definition.States.TryGetValue(leafId, out StateNode? node) ||
                node.Kind != StateNodeKind.Final)
            {
                return false;
            }
        }

        return true;
    }

    private static MachineTransitionResult Reject(MachineState currentState, string reason) =>
        new(currentState, [], WasRejected: true, RejectionReason: reason);

    private sealed record TransitionCandidateGroup(
        string SourceStateId,
        List<TransitionDefinition> Transitions);
}
