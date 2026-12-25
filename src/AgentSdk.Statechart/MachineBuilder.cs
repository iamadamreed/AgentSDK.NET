namespace AgentSdk.Statechart;

/// <summary>
/// Fluent builder DSL for authoring validated <see cref="MachineDefinition"/> instances.
/// </summary>
public sealed class MachineBuilder
{
    private readonly string _id;
    private readonly string _version;
    private readonly Dictionary<string, StateNode> _states = new(StringComparer.Ordinal);
    private readonly List<TransitionDefinition> _transitions = [];
    private string? _initialStateId;
    private string? _globalParkEvent = "PARK";
    private string? _globalResumeEvent = "RESUME";
    private string? _globalAbortEvent = "ABORT";
    private string? _globalEscalateEvent = "ESCALATE";
    private string? _globalClockEvent = "CLOCK";
    private TransitionGuardSpec? _globalResumeGuard;

    /// <summary>
    /// Initializes a new instance of the <see cref="MachineBuilder"/> class.
    /// </summary>
    /// <param name="id">The unique identifier for the machine definition.</param>
    /// <param name="version">The version string for the machine definition.</param>
    public MachineBuilder(string id, string version = "1.0.0")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _id = id;
        _version = version;
    }

    /// <summary>
    /// Sets the initial root state identifier entered when the machine starts.
    /// </summary>
    /// <param name="stateId">The initial state identifier.</param>
    /// <returns>This builder instance.</returns>
    public MachineBuilder WithInitialState(string stateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateId);
        _initialStateId = stateId;
        return this;
    }

    /// <summary>
    /// Configures the global park and resume event names. Pass <see langword="null"/> to disable either event.
    /// </summary>
    /// <param name="parkEvent">The event name that parks execution.</param>
    /// <param name="resumeEvent">The event name that resumes execution.</param>
    /// <returns>This builder instance.</returns>
    public MachineBuilder WithGlobalParkResume(string? parkEvent = "PARK", string? resumeEvent = "RESUME")
    {
        _globalParkEvent = parkEvent;
        _globalResumeEvent = resumeEvent;
        return this;
    }

    /// <summary>
    /// Configures the global abort, escalate, and clock event names. Pass <see langword="null"/> to disable any event.
    /// </summary>
    /// <param name="abortEvent">The event name that aborts execution.</param>
    /// <param name="escalateEvent">The event name that escalates execution.</param>
    /// <param name="clockEvent">The event name that records a clock tick.</param>
    /// <returns>This builder instance.</returns>
    public MachineBuilder WithGlobalEvents(
        string? abortEvent = "ABORT",
        string? escalateEvent = "ESCALATE",
        string? clockEvent = "CLOCK")
    {
        _globalAbortEvent = abortEvent;
        _globalEscalateEvent = escalateEvent;
        _globalClockEvent = clockEvent;
        return this;
    }

    /// <summary>
    /// Configures an optional guard evaluated before accepting <see cref="MachineDefinition.GlobalResumeEvent"/>.
    /// </summary>
    /// <param name="resumeGuard">The guard specification, or <see langword="null"/> to allow unguarded resume.</param>
    /// <returns>This builder instance.</returns>
    public MachineBuilder WithGlobalResumeGuard(TransitionGuardSpec? resumeGuard)
    {
        _globalResumeGuard = resumeGuard;
        return this;
    }

    /// <summary>
    /// Adds a state node to the definition.
    /// </summary>
    /// <param name="id">The unique state identifier.</param>
    /// <param name="kind">The structural kind of the state node.</param>
    /// <param name="initialChildId">Optional initial child (for compound) or default target (for history).</param>
    /// <param name="parentId">Optional parent state identifier.</param>
    /// <param name="childIds">Optional ordered direct child identifiers.</param>
    /// <param name="description">Optional human-readable description.</param>
    /// <param name="requiredStageGate">Optional required stage gate name.</param>
    /// <param name="agentSlug">Optional canonical agent slug.</param>
    /// <returns>This builder instance.</returns>
    public MachineBuilder AddState(
        string id,
        StateNodeKind kind = StateNodeKind.Atomic,
        string? initialChildId = null,
        string? parentId = null,
        IReadOnlyList<string>? childIds = null,
        string? description = null,
        string? requiredStageGate = null,
        string? agentSlug = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        _states[id] = new StateNode
        {
            Id = id,
            Kind = kind,
            InitialChildId = initialChildId,
            ParentId = parentId,
            ChildIds = childIds ?? [],
            Description = description,
            RequiredStageGate = requiredStageGate,
            AgentSlug = agentSlug,
        };

        return this;
    }

    /// <summary>
    /// Adds an atomic leaf state node.
    /// </summary>
    public MachineBuilder AddAtomic(
        string id,
        string? parentId = null,
        string? description = null,
        string? agentSlug = null,
        string? requiredStageGate = null) =>
        AddState(
            id,
            StateNodeKind.Atomic,
            parentId: parentId,
            description: description,
            agentSlug: agentSlug,
            requiredStageGate: requiredStageGate);

    /// <summary>
    /// Adds a terminal final state node.
    /// </summary>
    public MachineBuilder AddFinal(
        string id,
        string? parentId = null,
        string? description = null) =>
        AddState(id, StateNodeKind.Final, parentId: parentId, description: description);

    /// <summary>
    /// Adds a compound state node with an initial child state.
    /// </summary>
    public MachineBuilder AddCompound(
        string id,
        string initialChildId,
        string? parentId = null,
        string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initialChildId);
        return AddState(
            id,
            StateNodeKind.Compound,
            initialChildId: initialChildId,
            parentId: parentId,
            description: description);
    }

    /// <summary>
    /// Adds a parallel state node with concurrent child regions.
    /// </summary>
    public MachineBuilder AddParallel(
        string id,
        IReadOnlyList<string> childIds,
        string? parentId = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(childIds);
        return AddState(
            id,
            StateNodeKind.Parallel,
            parentId: parentId,
            childIds: childIds,
            description: description);
    }

    /// <summary>
    /// Adds a shallow history pseudo-state node.
    /// </summary>
    public MachineBuilder AddShallowHistory(
        string id,
        string parentId,
        string? defaultTargetId = null,
        string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentId);
        return AddState(
            id,
            StateNodeKind.ShallowHistory,
            initialChildId: defaultTargetId,
            parentId: parentId,
            description: description);
    }

    /// <summary>
    /// Adds a deep history pseudo-state node.
    /// </summary>
    public MachineBuilder AddDeepHistory(
        string id,
        string parentId,
        string? defaultTargetId = null,
        string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentId);
        return AddState(
            id,
            StateNodeKind.DeepHistory,
            initialChildId: defaultTargetId,
            parentId: parentId,
            description: description);
    }

    /// <summary>
    /// Adds a transition definition constructed from its components.
    /// </summary>
    public MachineBuilder AddTransition(
        string sourceStateId,
        string eventName,
        string targetStateId,
        TransitionGuardSpec? guard = null,
        string? incrementRetryKey = null,
        string? markGatePassed = null,
        string? requiredArtifactAdded = null,
        decimal? budgetCostUsd = null,
        IReadOnlyList<MachineEffect>? effects = null,
        bool clearPassedGates = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceStateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetStateId);

        _transitions.Add(new TransitionDefinition
        {
            SourceStateId = sourceStateId,
            EventName = eventName,
            TargetStateId = targetStateId,
            Guard = guard,
            IncrementRetryKey = incrementRetryKey,
            MarkGatePassed = markGatePassed,
            ClearPassedGates = clearPassedGates,
            RequiredArtifactAdded = requiredArtifactAdded,
            BudgetCostUsd = budgetCostUsd,
            Effects = effects ?? [],
        });

        return this;
    }

    /// <summary>
    /// Adds a preconstructed <see cref="TransitionDefinition"/>.
    /// </summary>
    /// <param name="transition">The transition definition to add.</param>
    /// <returns>This builder instance.</returns>
    public MachineBuilder AddTransition(TransitionDefinition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        _transitions.Add(transition);
        return this;
    }

    /// <summary>
    /// Links parent/child relationships, validates structural integrity, and produces an immutable <see cref="MachineDefinition"/>.
    /// </summary>
    /// <returns>The validated statechart definition.</returns>
    /// <exception cref="InvalidOperationException">Thrown when required states, initial targets, or transition endpoints are invalid.</exception>
    public MachineDefinition Build()
    {
        if (string.IsNullOrEmpty(_initialStateId))
        {
            throw new InvalidOperationException("InitialStateId must be configured before building the machine.");
        }

        if (!_states.ContainsKey(_initialStateId))
        {
            throw new InvalidOperationException($"Initial state '{_initialStateId}' is not defined.");
        }

        var normalized = new Dictionary<string, StateNode>(_states, StringComparer.Ordinal);
        NormalizeHierarchy(normalized);
        ValidateReferences(normalized, _transitions);

        return new MachineDefinition
        {
            Id = _id,
            Version = _version,
            InitialStateId = _initialStateId,
            States = normalized,
            Transitions = _transitions.ToArray(),
            GlobalParkEvent = _globalParkEvent,
            GlobalResumeEvent = _globalResumeEvent,
            GlobalAbortEvent = _globalAbortEvent,
            GlobalEscalateEvent = _globalEscalateEvent,
            GlobalClockEvent = _globalClockEvent,
            GlobalResumeGuard = _globalResumeGuard,
        };
    }

    private static void NormalizeHierarchy(Dictionary<string, StateNode> normalized)
    {
        var childLists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (StateNode node in normalized.Values)
        {
            if (node.ChildIds.Count > 0)
            {
                childLists[node.Id] = [.. node.ChildIds];
            }
        }

        foreach (StateNode parent in normalized.Values.ToArray())
        {
            foreach (string childId in parent.ChildIds)
            {
                if (!normalized.TryGetValue(childId, out StateNode? child))
                {
                    throw new InvalidOperationException($"Child state '{childId}' referenced by '{parent.Id}' is not defined.");
                }

                if (child.ParentId is null)
                {
                    normalized[childId] = child with { ParentId = parent.Id };
                }
            }
        }

        foreach (StateNode child in normalized.Values.ToArray())
        {
            if (child.ParentId is null)
            {
                continue;
            }

            if (!normalized.ContainsKey(child.ParentId))
            {
                throw new InvalidOperationException($"Parent state '{child.ParentId}' referenced by '{child.Id}' is not defined.");
            }

            if (!childLists.TryGetValue(child.ParentId, out List<string>? list))
            {
                list = [];
                childLists[child.ParentId] = list;
            }

            if (!list.Contains(child.Id, StringComparer.Ordinal))
            {
                list.Add(child.Id);
            }
        }

        foreach ((string parentId, List<string> children) in childLists)
        {
            normalized[parentId] = normalized[parentId] with { ChildIds = children.ToArray() };
        }
    }

    private static void ValidateReferences(
        Dictionary<string, StateNode> normalized,
        List<TransitionDefinition> transitions)
    {
        foreach (StateNode node in normalized.Values)
        {
            if (node.InitialChildId is not null && !normalized.ContainsKey(node.InitialChildId))
            {
                throw new InvalidOperationException($"InitialChildId '{node.InitialChildId}' on state '{node.Id}' is not defined.");
            }
        }

        foreach (TransitionDefinition transition in transitions)
        {
            if (!normalized.ContainsKey(transition.SourceStateId))
            {
                throw new InvalidOperationException($"Transition source state '{transition.SourceStateId}' is not defined.");
            }

            if (!normalized.ContainsKey(transition.TargetStateId))
            {
                throw new InvalidOperationException($"Transition target state '{transition.TargetStateId}' is not defined.");
            }
        }
    }
}
