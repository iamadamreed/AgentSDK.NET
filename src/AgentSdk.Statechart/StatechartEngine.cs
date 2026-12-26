using System.Globalization;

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
    private readonly TransitionGuardEvaluator _guards;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatechartEngine"/> class.
    /// </summary>
    /// <param name="customGuards">Optional dictionary of named custom guard predicates.</param>
    public StatechartEngine(
        IReadOnlyDictionary<string, Func<MachineContext, MachineInput, bool>>? customGuards = null)
    {
        _guards = new TransitionGuardEvaluator(customGuards);
    }

    /// <inheritdoc />
    public MachineState CreateInitialState(
        MachineDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        CompiledMachineIndex index = CompiledMachineIndex.Get(definition);
        var shallowHistory = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var deepHistory = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

        HashSet<string> initialLeaves = StatechartHierarchy.ResolveEntryLeaves(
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
            IsCompleted = StatechartHierarchy.ComputeIsCompleted(definition, initialLeaves, parkedFromStateId: null),
            ParkedFromStateId = null,
            DefinitionId = definition.Id,
            DefinitionVersion = definition.Version,
            StateHash = index.DefinitionHash,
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

        CompiledMachineIndex index = CompiledMachineIndex.Get(definition);
        string? compatibilityError = ValidateStateCompatibility(definition, index, currentState);
        if (compatibilityError is not null)
        {
            return Reject(currentState, compatibilityError);
        }

        if (currentState.IsCompleted)
        {
            return Reject(currentState, "Machine is already completed.");
        }

        MachineTransitionResult? globalResult = TryHandleGlobalEvent(definition, index, currentState, input);
        if (globalResult is not null)
        {
            return globalResult;
        }

        MachineContext candidateContext = ApplyInputPreMerge(currentState.Context, input);
        List<TransitionDefinition[]> matchedGroups = FindMatchedTransitionGroups(
            index,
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
            index,
            currentState,
            candidateContext,
            input,
            selectedTransitions);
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

        CompiledMachineIndex index = CompiledMachineIndex.Get(definition);
        string nextStateId = stepResult.NextState.ParkedFromStateId is not null &&
                             definition.States.ContainsKey("Parked")
            ? "Parked"
            : StatechartHierarchy.SummarizeActiveState(index, stepResult.NextState.ActiveLeafIds);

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

        CompiledMachineIndex index = CompiledMachineIndex.Get(definition);
        SortedSet<string> candidateEvents = index.GetOutgoingEvents(currentState.ActiveLeafIds);
        var enabledEvents = new SortedSet<string>(StringComparer.Ordinal);

        foreach (string eventName in candidateEvents)
        {
            if (IsEventEnabled(index, currentState, eventName))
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

    private MachineTransitionResult? TryHandleGlobalEvent(
        MachineDefinition definition,
        CompiledMachineIndex index,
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
            return HandleGlobalEscalate(definition, index, currentState);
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
            return HandleGlobalPark(definition, index, currentState);
        }

        return null;
    }

    private static string? ValidateStateCompatibility(
        MachineDefinition definition,
        CompiledMachineIndex index,
        MachineState state)
    {
        if (!string.Equals(state.DefinitionId, definition.Id, StringComparison.Ordinal))
        {
            return $"State DefinitionId '{state.DefinitionId ?? "(null)"}' does not match definition '{definition.Id}'.";
        }

        if (!string.Equals(state.DefinitionVersion, definition.Version, StringComparison.Ordinal))
        {
            return $"State DefinitionVersion '{state.DefinitionVersion ?? "(null)"}' does not match definition version '{definition.Version}'.";
        }

        string expectedHash = index.DefinitionHash;
        if (!string.Equals(state.StateHash, expectedHash, StringComparison.Ordinal))
        {
            return $"State hash '{state.StateHash ?? "(null)"}' does not match definition hash '{expectedHash}'.";
        }

        return null;
    }

    private (List<TransitionDefinition> Selected, string? FirstError) SelectAcceptedTransitions(
        List<TransitionDefinition[]> matchedGroups,
        MachineContext candidateContext,
        MachineInput input)
    {
        List<TransitionDefinition> selectedTransitions = [];
        string? firstGuardError = null;

        foreach (TransitionDefinition[] transitions in matchedGroups)
        {
            for (int i = 0; i < transitions.Length; i++)
            {
                TransitionDefinition candidate = transitions[i];
                string? error = _guards.EvaluateGuard(candidate, candidateContext, input);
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
        CompiledMachineIndex index,
        MachineState currentState,
        MachineContext candidateContext,
        MachineInput input,
        List<TransitionDefinition> selectedTransitions)
    {
        var nextLeaves = new HashSet<string>(currentState.ActiveLeafIds, StringComparer.Ordinal);
        Dictionary<string, IReadOnlySet<string>>? mutableShallow = null;
        Dictionary<string, IReadOnlySet<string>>? mutableDeep = null;
        MachineContext nextContext = candidateContext;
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
                index,
                transition,
                nextLeaves,
                currentState.ShallowHistory,
                currentState.DeepHistory,
                ref mutableShallow,
                ref mutableDeep,
                ref nextContext,
                emittedEffects);
        }

        RunParallelAutoCompletions(
            definition,
            index,
            nextLeaves,
            currentState.ShallowHistory,
            currentState.DeepHistory,
            ref mutableShallow,
            ref mutableDeep,
            ref nextContext,
            emittedEffects);

        var nextState = new MachineState
        {
            ActiveLeafIds = nextLeaves,
            ShallowHistory = mutableShallow ?? currentState.ShallowHistory,
            DeepHistory = mutableDeep ?? currentState.DeepHistory,
            Context = nextContext,
            IsCompleted = StatechartHierarchy.ComputeIsCompleted(definition, nextLeaves, parkedFromStateId: null),
            ParkedFromStateId = null,
            DefinitionId = definition.Id,
            DefinitionVersion = definition.Version,
            StateHash = currentState.StateHash,
        };

        return new MachineTransitionResult(nextState, emittedEffects);
    }

    private bool IsEventEnabled(
        CompiledMachineIndex index,
        MachineState currentState,
        string eventName)
    {
        List<TransitionDefinition[]> groups = FindMatchedTransitionGroups(
            index,
            currentState.ActiveLeafIds,
            eventName);

        var probeInput = new MachineInput(eventName);
        foreach (TransitionDefinition[] transitions in groups)
        {
            for (int i = 0; i < transitions.Length; i++)
            {
                if (_guards.EvaluateGuard(transitions[i], currentState.Context, probeInput) is null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static MachineTransitionResult HandleGlobalPark(
        MachineDefinition definition,
        CompiledMachineIndex index,
        MachineState currentState)
    {
        Dictionary<string, IReadOnlySet<string>>? mutableShallow = null;
        Dictionary<string, IReadOnlySet<string>>? mutableDeep = null;

        StatechartHierarchy.RecordHistoryForAncestors(
            index,
            currentState.ActiveLeafIds,
            stopAtAncestor: null,
            currentState.ShallowHistory,
            currentState.DeepHistory,
            ref mutableShallow,
            ref mutableDeep);

        Dictionary<string, IReadOnlySet<string>> nextShallow =
            StatechartHierarchy.EnsureMutableHistory(currentState.ShallowHistory, ref mutableShallow);
        Dictionary<string, IReadOnlySet<string>> nextDeep =
            StatechartHierarchy.EnsureMutableHistory(currentState.DeepHistory, ref mutableDeep);

        string parkedFromId = StatechartHierarchy.SummarizeActiveState(index, currentState.ActiveLeafIds);
        nextDeep[parkedFromId] = new HashSet<string>(currentState.ActiveLeafIds, StringComparer.Ordinal);

        if (definition.States.TryGetValue(parkedFromId, out StateNode? parkedNode) &&
            parkedNode.ChildIds.Count > 0)
        {
            var directChildren = new HashSet<string>(StringComparer.Ordinal);
            foreach (string leaf in currentState.ActiveLeafIds)
            {
                string? directChild = StatechartHierarchy.FindDirectChildContaining(index, parkedFromId, leaf);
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
            ? StatechartHierarchy.ResolveEntryLeaves(definition, "Parked", nextShallow, nextDeep)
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
        string targetId = definition.States.ContainsKey("Aborted")
            ? "Aborted"
            : definition.States.ContainsKey("Escalated")
                ? "Escalated"
                : "Aborted";

        HashSet<string> nextLeaves = definition.States.ContainsKey(targetId)
            ? StatechartHierarchy.ResolveEntryLeaves(definition, targetId, currentState.ShallowHistory, currentState.DeepHistory)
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
        CompiledMachineIndex index,
        MachineState currentState)
    {
        string fromStateId = currentState.ParkedFromStateId
            ?? StatechartHierarchy.SummarizeActiveState(index, currentState.ActiveLeafIds);

        const string targetId = "Escalated";
        HashSet<string> nextLeaves = definition.States.ContainsKey(targetId)
            ? StatechartHierarchy.ResolveEntryLeaves(definition, targetId, currentState.ShallowHistory, currentState.DeepHistory)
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
            && int.TryParse(rawTick, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed + 1
            : 1;
        nextVars["clock_tick"] = tick.ToString(CultureInfo.InvariantCulture);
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

        string? guardError = _guards.EvaluateGlobalResumeGuard(definition, parkedFrom, nextContext, input);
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
            IsCompleted = StatechartHierarchy.ComputeIsCompleted(definition, restoredLeaves, parkedFromStateId: null),
            ParkedFromStateId = null,
        };

        return new MachineTransitionResult(nextState, []);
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
            ? StatechartHierarchy.ResolveEntryLeaves(definition, parkedFrom, currentState.ShallowHistory, currentState.DeepHistory)
            : null;
    }

    private static List<TransitionDefinition[]> FindMatchedTransitionGroups(
        CompiledMachineIndex index,
        IReadOnlySet<string> activeLeafIds,
        string eventName)
    {
        var winningSources = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<TransitionDefinition[]>();

        foreach (string leafId in activeLeafIds.Order(StringComparer.Ordinal))
        {
            string[] chain = index.GetAncestorChain(leafId);
            for (int i = 0; i < chain.Length; i++)
            {
                string ancestorId = chain[i];
                TransitionDefinition[] matching = index.GetTransitions(ancestorId, eventName);
                if (matching.Length > 0)
                {
                    if (winningSources.Add(ancestorId))
                    {
                        groups.Add(matching);
                    }

                    break;
                }
            }
        }

        return groups;
    }

    private static void ApplySingleTransition(
        MachineDefinition definition,
        CompiledMachineIndex index,
        TransitionDefinition transition,
        HashSet<string> activeLeaves,
        IReadOnlyDictionary<string, IReadOnlySet<string>> baseShallow,
        IReadOnlyDictionary<string, IReadOnlySet<string>> baseDeep,
        ref Dictionary<string, IReadOnlySet<string>>? mutableShallow,
        ref Dictionary<string, IReadOnlySet<string>>? mutableDeep,
        ref MachineContext context,
        List<MachineEffect> emittedEffects)
    {
        string? lca = StatechartHierarchy.FindLowestCommonAncestor(definition, index, transition.SourceStateId, transition.TargetStateId);
        string exitRoot = StatechartHierarchy.FindExitRoot(index, transition.SourceStateId, lca);

        var exitedLeaves = new HashSet<string>(StringComparer.Ordinal);
        foreach (string leaf in activeLeaves)
        {
            if (StatechartHierarchy.IsDescendantOrSelf(index, leaf, exitRoot))
            {
                exitedLeaves.Add(leaf);
            }
        }

        if (exitedLeaves.Count == 0 && activeLeaves.Contains(transition.SourceStateId))
        {
            exitedLeaves.Add(transition.SourceStateId);
        }

        // Record shallow/deep history only for ancestors strictly below the LCA.
        StatechartHierarchy.RecordHistoryForAncestors(
            index,
            exitedLeaves,
            lca,
            baseShallow,
            baseDeep,
            ref mutableShallow,
            ref mutableDeep);

        foreach (string exited in exitedLeaves)
        {
            activeLeaves.Remove(exited);
        }

        HashSet<string> enteredLeaves = StatechartHierarchy.ResolveEntryLeaves(
            definition,
            transition.TargetStateId,
            mutableShallow ?? baseShallow,
            mutableDeep ?? baseDeep);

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
        CompiledMachineIndex index,
        HashSet<string> activeLeaves,
        IReadOnlyDictionary<string, IReadOnlySet<string>> baseShallow,
        IReadOnlyDictionary<string, IReadOnlySet<string>> baseDeep,
        ref Dictionary<string, IReadOnlySet<string>>? mutableShallow,
        ref Dictionary<string, IReadOnlySet<string>>? mutableDeep,
        ref MachineContext context,
        List<MachineEffect> emittedEffects)
    {
        StateNode[] parallelNodes = index.ParallelNodes;
        if (parallelNodes.Length == 0)
        {
            return;
        }

        int maxIterations = Math.Max(definition.States.Count, 1);
        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            bool firedAny = false;

            for (int i = 0; i < parallelNodes.Length; i++)
            {
                StateNode node = parallelNodes[i];
                if (!StatechartHierarchy.IsParallelNodeComplete(definition, index, node, activeLeaves))
                {
                    continue;
                }

                TransitionDefinition? completion = FindParallelCompletionTransition(index, node.Id, context);
                if (completion is null)
                {
                    continue;
                }

                ApplySingleTransition(
                    definition,
                    index,
                    completion,
                    activeLeaves,
                    baseShallow,
                    baseDeep,
                    ref mutableShallow,
                    ref mutableDeep,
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
        CompiledMachineIndex index,
        string parallelId,
        MachineContext context)
    {
        string qualifiedEvent = $"@done.{parallelId}";

        TransitionDefinition? firstQualified = FindAcceptedTransition(index, parallelId, qualifiedEvent, context);
        if (firstQualified is not null)
        {
            return firstQualified;
        }

        return FindAcceptedTransition(index, parallelId, "done", context);
    }

    private TransitionDefinition? FindAcceptedTransition(
        CompiledMachineIndex index,
        string sourceStateId,
        string eventName,
        MachineContext context)
    {
        TransitionDefinition[] candidates = index.GetTransitions(sourceStateId, eventName);
        if (candidates.Length == 0)
        {
            return null;
        }

        var probe = new MachineInput(eventName);
        for (int i = 0; i < candidates.Length; i++)
        {
            if (_guards.EvaluateGuard(candidates[i], context, probe) is null)
            {
                return candidates[i];
            }
        }

        return null;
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

    private static MachineTransitionResult Reject(MachineState currentState, string reason) =>
        new(currentState, [], WasRejected: true, RejectionReason: reason);
}
