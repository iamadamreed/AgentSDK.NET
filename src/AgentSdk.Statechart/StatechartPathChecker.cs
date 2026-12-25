using System.Text;

namespace AgentSdk.Statechart;

/// <summary>
/// Static breadth-first statechart verifier proving absence of dead-end traps,
/// boundedness of retry cycles, and gate-ordering safety invariants.
/// </summary>
/// <remarks>
/// <para>
/// <b>Finite BFS state key:</b> deduplication clamps each retry counter at its maximum declared
/// <see cref="TransitionGuardSpec.MaxRetries"/> bound and collapses any remaining budget below
/// the lowest <see cref="TransitionGuardSpec.MinRemainingBudgetUsd"/> threshold into a single
/// sentinel bucket, keeping symbolic exploration finite without hiding guard transitions.
/// </para>
/// <para>
/// <b>Violations:</b> reports <c>DeadEnd</c> (exempting <c>Parked</c> when
/// <see cref="MachineDefinition.GlobalResumeEvent"/> is set), <c>MissingRequiredGate</c>,
/// <c>UnboundedCycle</c> (unless a retry key guarded by <c>MaxRetries</c> is incremented or
/// positive <c>BudgetCostUsd</c> is deducted for a <c>MinRemainingBudgetUsd</c> guard), and
/// <c>StateSpaceExceeded</c>.
/// </para>
/// </remarks>
public sealed class StatechartPathChecker
{
    private readonly StatechartEngine _engine;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatechartPathChecker"/> class.
    /// </summary>
    /// <param name="engine">Optional engine instance used during exploration.</param>
    public StatechartPathChecker(StatechartEngine? engine = null)
    {
        _engine = engine ?? new StatechartEngine();
    }

    /// <summary>
    /// Explores reachable configurations of <paramref name="definition"/> and checks for
    /// dead-end non-final states and unbounded retry cycles.
    /// </summary>
    /// <param name="definition">The statechart definition to verify.</param>
    /// <param name="initialBudgetUsd">Initial USD budget used during symbolic exploration.</param>
    /// <param name="maxExploredStates">Safety cap on the number of explored BFS states.</param>
    /// <returns>The verification report.</returns>
    public PathCheckReport Check(
        MachineDefinition definition,
        decimal initialBudgetUsd = 10.0m,
        int maxExploredStates = 50_000)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExploredStates);

        var violations = new List<PathCheckViolation>();
        var reachableNodeIds = new HashSet<string>(StringComparer.Ordinal);
        int explored = Explore(
            definition,
            initialBudgetUsd,
            maxExploredStates,
            reachableNodeIds,
            checkDeadEnds: true,
            targetStateIds: null,
            requiredPassedGates: null,
            violations);

        CheckUnboundedCycles(definition, reachableNodeIds, violations);

        return new PathCheckReport(
            IsValid: violations.Count == 0,
            ExploredStates: explored,
            Violations: violations);
    }

    /// <summary>
    /// Proves via BFS that none of <paramref name="targetStateIds"/> can be reached unless
    /// every gate in <paramref name="requiredPassedGates"/> has already passed.
    /// </summary>
    /// <param name="definition">The statechart definition to verify.</param>
    /// <param name="targetStateIds">Protected target state identifiers (for example, <c>Ship</c>, <c>Done</c>).</param>
    /// <param name="requiredPassedGates">Gate names that must have passed prior to entering any target state.</param>
    /// <param name="initialBudgetUsd">Initial USD budget used during symbolic exploration.</param>
    /// <param name="maxExploredStates">Safety cap on the number of explored BFS states.</param>
    /// <returns>The verification report.</returns>
    public PathCheckReport CheckMustPassBefore(
        MachineDefinition definition,
        IReadOnlyList<string> targetStateIds,
        IReadOnlyList<string> requiredPassedGates,
        decimal initialBudgetUsd = 10.0m,
        int maxExploredStates = 50_000)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(targetStateIds);
        ArgumentNullException.ThrowIfNull(requiredPassedGates);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExploredStates);

        var violations = new List<PathCheckViolation>();
        var reachableNodeIds = new HashSet<string>(StringComparer.Ordinal);
        int explored = Explore(
            definition,
            initialBudgetUsd,
            maxExploredStates,
            reachableNodeIds,
            checkDeadEnds: false,
            targetStateIds: new HashSet<string>(targetStateIds, StringComparer.Ordinal),
            requiredPassedGates: requiredPassedGates,
            violations);

        return new PathCheckReport(
            IsValid: violations.Count == 0,
            ExploredStates: explored,
            Violations: violations);
    }

    private int Explore(
        MachineDefinition definition,
        decimal initialBudgetUsd,
        int maxExploredStates,
        HashSet<string> reachableNodeIds,
        bool checkDeadEnds,
        HashSet<string>? targetStateIds,
        IReadOnlyList<string>? requiredPassedGates,
        List<PathCheckViolation> violations)
    {
        Dictionary<string, int> maxRetryBounds = CollectMaxRetryBounds(definition);
        HashSet<string> observableHistoryKeys = CollectObservableHistoryKeys(definition);
        bool tracksBudget = definition.Transitions.Any(static t => t.Guard?.MinRemainingBudgetUsd is not null);
        decimal minBudgetThreshold = definition.Transitions
            .Where(static t => t.Guard?.MinRemainingBudgetUsd is not null)
            .Select(static t => t.Guard!.MinRemainingBudgetUsd!.Value)
            .DefaultIfEmpty(0m)
            .Min();

        MachineState initialState = _engine.CreateInitialState(definition, initialBudgetUsd);
        string initialKey = BuildStateKey(initialState, maxRetryBounds, observableHistoryKeys, tracksBudget, minBudgetThreshold);

        var visited = new HashSet<string>(StringComparer.Ordinal) { initialKey };
        var reportedDeadEnds = new HashSet<string>(StringComparer.Ordinal);
        var reportedInvariantViolations = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(MachineState State, string[] Path)>();
        queue.Enqueue((initialState, []));

        int explored = 0;

        while (queue.Count > 0)
        {
            if (explored >= maxExploredStates)
            {
                violations.Add(new PathCheckViolation(
                    "StateSpaceExceeded",
                    definition.InitialStateId,
                    $"BFS exceeded maximum explored state limit ({maxExploredStates.ToString(System.Globalization.CultureInfo.InvariantCulture)})."));
                break;
            }

            (MachineState current, string[] path) = queue.Dequeue();
            explored++;

            RecordReachableNodes(definition, current, reachableNodeIds);
            CheckRequiredGates(definition, current, path, targetStateIds, requiredPassedGates, reportedInvariantViolations, violations);

            if (current.IsCompleted)
            {
                continue;
            }

            int acceptedTransitions = EnqueueSuccessors(
                definition, current, path, maxRetryBounds, observableHistoryKeys, tracksBudget, minBudgetThreshold, visited, queue);

            if (checkDeadEnds && acceptedTransitions == 0)
            {
                RecordDeadEndIfNeeded(definition, current, path, reportedDeadEnds, violations);
            }
        }

        return explored;
    }

    private static void RecordReachableNodes(
        MachineDefinition definition,
        MachineState current,
        HashSet<string> reachableNodeIds)
    {
        foreach (string leafId in current.ActiveLeafIds)
        {
            foreach (string ancestorId in StatechartEngine.GetAncestorChain(definition, leafId))
            {
                reachableNodeIds.Add(ancestorId);
            }
        }
    }

    private static void CheckRequiredGates(
        MachineDefinition definition,
        MachineState current,
        string[] path,
        HashSet<string>? targetStateIds,
        IReadOnlyList<string>? requiredPassedGates,
        HashSet<string> reportedInvariantViolations,
        List<PathCheckViolation> violations)
    {
        if (targetStateIds is null || requiredPassedGates is null)
        {
            return;
        }

        foreach (string targetId in targetStateIds)
        {
            bool targetActive = current.ActiveLeafIds.Any(
                leaf => StatechartEngine.IsDescendantOrSelf(definition, leaf, targetId));

            if (!targetActive)
            {
                continue;
            }

            foreach (string gate in requiredPassedGates)
            {
                if (current.Context.PassedGates.Contains(gate))
                {
                    continue;
                }

                if (reportedInvariantViolations.Add($"{targetId}|{gate}"))
                {
                    violations.Add(new PathCheckViolation(
                        "MissingRequiredGate",
                        targetId,
                        $"State '{targetId}' is reachable without passing required gate '{gate}'.",
                        path));
                }
            }
        }
    }

    private int EnqueueSuccessors(
        MachineDefinition definition,
        MachineState current,
        string[] path,
        Dictionary<string, int> maxRetryBounds,
        HashSet<string> observableHistoryKeys,
        bool tracksBudget,
        decimal minBudgetThreshold,
        HashSet<string> visited,
        Queue<(MachineState State, string[] Path)> queue)
    {
        int acceptedTransitions = 0;
        foreach (string eventName in CollectOutgoingEvents(definition, current))
        {
            MachineTransitionResult step = _engine.Step(definition, current, new MachineInput(eventName));
            if (step.WasRejected)
            {
                continue;
            }

            bool isGlobalEscape =
                (!string.IsNullOrEmpty(definition.GlobalParkEvent) &&
                 string.Equals(eventName, definition.GlobalParkEvent, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(definition.GlobalAbortEvent) &&
                 string.Equals(eventName, definition.GlobalAbortEvent, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(definition.GlobalEscalateEvent) &&
                 string.Equals(eventName, definition.GlobalEscalateEvent, StringComparison.Ordinal));
            if (!isGlobalEscape)
            {
                acceptedTransitions++;
            }
            string nextKey = BuildStateKey(step.NextState, maxRetryBounds, observableHistoryKeys, tracksBudget, minBudgetThreshold);
            if (visited.Add(nextKey))
            {
                queue.Enqueue((step.NextState, [.. path, eventName]));
            }
        }

        return acceptedTransitions;
    }

    private static void RecordDeadEndIfNeeded(
        MachineDefinition definition,
        MachineState current,
        string[] path,
        HashSet<string> reportedDeadEnds,
        List<PathCheckViolation> violations)
    {
        string summary = StatechartEngine.SummarizeActiveState(definition, current.ActiveLeafIds);
        bool isParkedWithResume =
            (string.Equals(summary, "Parked", StringComparison.Ordinal) || current.ParkedFromStateId is not null) &&
            !string.IsNullOrEmpty(definition.GlobalResumeEvent);

        if (!isParkedWithResume && reportedDeadEnds.Add(summary))
        {
            violations.Add(new PathCheckViolation(
                "DeadEnd",
                summary,
                $"Non-final state '{summary}' has no enabled outgoing transitions.",
                path));
        }
    }

    private static void CheckUnboundedCycles(
        MachineDefinition definition,
        HashSet<string> reachableNodeIds,
        List<PathCheckViolation> violations)
    {
        Dictionary<string, List<(string Target, TransitionDefinition? Transition)>> adjacency =
            BuildCycleAdjacency(definition, reachableNodeIds);

        string[] orderedNodes = reachableNodeIds.Order(StringComparer.Ordinal).ToArray();
        var reportedCycles = new HashSet<string>(StringComparer.Ordinal);
        const int maxCyclesReported = 32;

        foreach (string startNode in orderedNodes)
        {
            if (reportedCycles.Count >= maxCyclesReported)
            {
                break;
            }

            var context = new CycleSearchContext(startNode, adjacency, reportedCycles, maxCyclesReported, violations);
            FindCyclesFrom(context, startNode);
        }
    }

    private static Dictionary<string, List<(string Target, TransitionDefinition? Transition)>> BuildCycleAdjacency(
        MachineDefinition definition,
        HashSet<string> reachableNodeIds)
    {
        var adjacency = new Dictionary<string, List<(string Target, TransitionDefinition? Transition)>>(StringComparer.Ordinal);
        foreach (string nodeId in reachableNodeIds)
        {
            adjacency[nodeId] = [];
        }

        AddTransitionEdges(definition, reachableNodeIds, adjacency);
        AddImplicitEntryEdges(definition, reachableNodeIds, adjacency);
        return adjacency;
    }

    private static void AddTransitionEdges(
        MachineDefinition definition,
        HashSet<string> reachableNodeIds,
        Dictionary<string, List<(string Target, TransitionDefinition? Transition)>> adjacency)
    {
        for (int i = 0; i < definition.Transitions.Count; i++)
        {
            TransitionDefinition t = definition.Transitions[i];
            if (!reachableNodeIds.Contains(t.SourceStateId) || !reachableNodeIds.Contains(t.TargetStateId))
            {
                continue;
            }

            if ((!string.IsNullOrEmpty(definition.GlobalParkEvent) &&
                 string.Equals(t.EventName, definition.GlobalParkEvent, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(definition.GlobalResumeEvent) &&
                 string.Equals(t.EventName, definition.GlobalResumeEvent, StringComparison.Ordinal)))
            {
                continue;
            }

            adjacency[t.SourceStateId].Add((t.TargetStateId, t));
        }
    }

    private static void AddImplicitEntryEdges(
        MachineDefinition definition,
        HashSet<string> reachableNodeIds,
        Dictionary<string, List<(string Target, TransitionDefinition? Transition)>> adjacency)
    {
        foreach (string nodeId in reachableNodeIds)
        {
            if (!definition.States.TryGetValue(nodeId, out StateNode? node))
            {
                continue;
            }

            if (node.Kind == StateNodeKind.Compound)
            {
                string? childId = node.InitialChildId ?? (node.ChildIds.Count > 0 ? node.ChildIds[0] : null);
                if (childId is not null && reachableNodeIds.Contains(childId))
                {
                    adjacency[nodeId].Add((childId, null));
                }
            }
            else if (node.Kind == StateNodeKind.Parallel)
            {
                foreach (string childId in node.ChildIds)
                {
                    if (reachableNodeIds.Contains(childId))
                    {
                        adjacency[nodeId].Add((childId, null));
                    }
                }
            }
        }
    }

    private static void FindCyclesFrom(CycleSearchContext context, string currentNode)
    {
        if (context.ReportedCycles.Count >= context.MaxCyclesReported ||
            !context.Adjacency.TryGetValue(currentNode, out List<(string Target, TransitionDefinition? Transition)>? edges))
        {
            return;
        }

        foreach ((string target, TransitionDefinition? transition) in edges)
        {
            if (string.Equals(target, context.StartNode, StringComparison.Ordinal))
            {
                context.PathEdges.Add(transition);
                ReportIfUnbounded(context);
                context.PathEdges.RemoveAt(context.PathEdges.Count - 1);
                continue;
            }

            if (string.Compare(target, context.StartNode, StringComparison.Ordinal) < 0 ||
                !context.OnPath.Add(target))
            {
                continue;
            }

            context.PathNodes.Add(target);
            context.PathEdges.Add(transition);
            FindCyclesFrom(context, target);
            context.PathEdges.RemoveAt(context.PathEdges.Count - 1);
            context.PathNodes.RemoveAt(context.PathNodes.Count - 1);
            context.OnPath.Remove(target);
        }
    }

    private static void ReportIfUnbounded(CycleSearchContext context)
    {
        if (IsCycleBounded(context.PathEdges))
        {
            return;
        }

        string cycleKey = string.Join(" -> ", context.PathNodes) + " -> " + context.StartNode;
        if (!context.ReportedCycles.Add(cycleKey))
        {
            return;
        }

        string[] eventPath = context.PathEdges
            .Where(static e => e is not null)
            .Select(static e => e!.EventName)
            .ToArray();

        context.Violations.Add(new PathCheckViolation(
            "UnboundedCycle",
            context.StartNode,
            $"Cycle [{cycleKey}] is not strictly bounded by a retry counter or budget guard.",
            eventPath));
    }

    private sealed class CycleSearchContext(
        string startNode,
        Dictionary<string, List<(string Target, TransitionDefinition? Transition)>> adjacency,
        HashSet<string> reportedCycles,
        int maxCyclesReported,
        List<PathCheckViolation> violations)
    {
        public string StartNode { get; } = startNode;
        public Dictionary<string, List<(string Target, TransitionDefinition? Transition)>> Adjacency { get; } = adjacency;
        public List<string> PathNodes { get; } = [startNode];
        public List<TransitionDefinition?> PathEdges { get; } = [];
        public HashSet<string> OnPath { get; } = new(StringComparer.Ordinal) { startNode };
        public HashSet<string> ReportedCycles { get; } = reportedCycles;
        public int MaxCyclesReported { get; } = maxCyclesReported;
        public List<PathCheckViolation> Violations { get; } = violations;
    }

    private static bool IsCycleBounded(List<TransitionDefinition?> cycleEdges)
    {
        var incrementedKeys = new HashSet<string>(StringComparer.Ordinal);
        bool deductsBudget = false;

        foreach (TransitionDefinition? edge in cycleEdges)
        {
            if (edge is null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(edge.IncrementRetryKey))
            {
                incrementedKeys.Add(edge.IncrementRetryKey);
            }

            if (edge.BudgetCostUsd is { } cost && cost > 0m)
            {
                deductsBudget = true;
            }
        }

        foreach (TransitionDefinition? edge in cycleEdges)
        {
            if (edge?.Guard is null)
            {
                continue;
            }

            if (edge.Guard.MaxRetries is not null)
            {
                string key = StatechartEngine.GetEffectiveRetryKey(edge);
                if (incrementedKeys.Contains(key))
                {
                    return true;
                }
            }

            if (edge.Guard.MinRemainingBudgetUsd is not null && deductsBudget)
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> CollectOutgoingEvents(
        MachineDefinition definition,
        MachineState current)
    {
        if (current.ParkedFromStateId is not null)
        {
            return string.IsNullOrEmpty(definition.GlobalResumeEvent)
                ? []
                : [definition.GlobalResumeEvent];
        }

        var events = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string leafId in current.ActiveLeafIds)
        {
            foreach (string ancestorId in StatechartEngine.GetAncestorChain(definition, leafId))
            {
                for (int i = 0; i < definition.Transitions.Count; i++)
                {
                    TransitionDefinition t = definition.Transitions[i];
                    if (string.Equals(t.SourceStateId, ancestorId, StringComparison.Ordinal) &&
                        !StatechartEngine.IsInternalDoneEvent(t.EventName))
                    {
                        events.Add(t.EventName);
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(definition.GlobalParkEvent))
        {
            events.Add(definition.GlobalParkEvent);
        }

        return [.. events];
    }

    private static HashSet<string> CollectObservableHistoryKeys(MachineDefinition definition)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (StateNode node in definition.States.Values)
        {
            if (node.Kind is StateNodeKind.ShallowHistory or StateNodeKind.DeepHistory && node.ParentId is not null)
            {
                keys.Add(node.ParentId);
            }
        }

        return keys;
    }

    private static Dictionary<string, int> CollectMaxRetryBounds(MachineDefinition definition)
    {
        var bounds = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < definition.Transitions.Count; i++)
        {
            TransitionDefinition t = definition.Transitions[i];
            if (t.Guard?.MaxRetries is { } maxRetries)
            {
                string key = StatechartEngine.GetEffectiveRetryKey(t);
                bounds[key] = bounds.TryGetValue(key, out int existing)
                    ? Math.Max(existing, maxRetries)
                    : maxRetries;
            }
        }

        return bounds;
    }

    private static string BuildStateKey(
        MachineState state,
        Dictionary<string, int> maxRetryBounds,
        HashSet<string> observableHistoryKeys,
        bool tracksBudget,
        decimal minBudgetThreshold)
    {
        var sb = new StringBuilder();
        sb.Append("L:");
        sb.AppendJoin(',', state.ActiveLeafIds.Order(StringComparer.Ordinal));

        sb.Append("|G:");
        sb.AppendJoin(',', state.Context.PassedGates.Order(StringComparer.Ordinal));

        sb.Append("|A:");
        sb.AppendJoin(',', state.Context.PresentArtifacts.Order(StringComparer.Ordinal));

        sb.Append("|V:");
        AppendSortedDictionary(sb, state.Context.Variables);

        sb.Append("|P:");
        sb.Append(state.ParkedFromStateId ?? string.Empty);

        sb.Append("|SH:");
        AppendHistoryMap(sb, state.ShallowHistory, observableHistoryKeys, extraKey: null);

        sb.Append("|DH:");
        AppendHistoryMap(sb, state.DeepHistory, observableHistoryKeys, state.ParkedFromStateId);

        sb.Append("|R:");
        bool firstRetry = true;
        foreach ((string key, int bound) in maxRetryBounds.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!firstRetry)
            {
                sb.Append(',');
            }

            firstRetry = false;
            int clamped = Math.Min(state.Context.RetryCounts.GetValueOrDefault(key, 0), bound);
            sb.Append(key)
                .Append('=')
                .Append(clamped.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (tracksBudget)
        {
            // Clamp below the minimum threshold so budget exhaustion collapses into one BFS bucket.
            decimal clampedBudget = state.Context.RemainingBudgetUsd < minBudgetThreshold
                ? minBudgetThreshold - 1m
                : state.Context.RemainingBudgetUsd;
            sb.Append("|B:");
            sb.Append(clampedBudget.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static void AppendSortedDictionary(StringBuilder sb, IReadOnlyDictionary<string, string> values)
    {
        bool first = true;
        foreach (string key in values.Keys.Order(StringComparer.Ordinal))
        {
            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            sb.Append(key).Append('=').Append(values[key]);
        }
    }

    private static void AppendHistoryMap(
        StringBuilder sb,
        IReadOnlyDictionary<string, IReadOnlySet<string>> history,
        HashSet<string> observableKeys,
        string? extraKey)
    {
        bool first = true;
        foreach (string key in history.Keys.Order(StringComparer.Ordinal))
        {
            if (!observableKeys.Contains(key) && !string.Equals(key, extraKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (!first)
            {
                sb.Append(';');
            }

            first = false;
            sb.Append(key).Append("=[");
            sb.AppendJoin(',', history[key].Order(StringComparer.Ordinal));
            sb.Append(']');
        }
    }
}
