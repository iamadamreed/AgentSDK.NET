namespace AgentSdk.Statechart;

/// <summary>
/// Immutable, serializable intermediate representation of a statechart machine definition.
/// </summary>
public sealed record MachineDefinition
{
    /// <summary>
    /// Gets the unique identifier of the statechart definition.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the schema/definition version string.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// Gets the identifier of the initial root state entered when starting the machine.
    /// </summary>
    public required string InitialStateId { get; init; }

    /// <summary>
    /// Gets the map of state identifiers to state node definitions.
    /// </summary>
    public required IReadOnlyDictionary<string, StateNode> States { get; init; }

    /// <summary>
    /// Gets the ordered list of transition definitions.
    /// </summary>
    public required IReadOnlyList<TransitionDefinition> Transitions { get; init; }

    /// <summary>
    /// Gets the optional global event name that pauses execution and stores deep history.
    /// </summary>
    public string? GlobalParkEvent { get; init; } = "PARK";

    /// <summary>
    /// Gets the optional global event name that resumes execution from stored deep history.
    /// </summary>
    public string? GlobalResumeEvent { get; init; } = "RESUME";

    /// <summary>
    /// Gets the optional global event name that aborts execution immediately from any non-completed state.
    /// </summary>
    public string? GlobalAbortEvent { get; init; } = "ABORT";

    /// <summary>
    /// Gets the optional global event name that escalates execution immediately from any non-completed state.
    /// </summary>
    public string? GlobalEscalateEvent { get; init; } = "ESCALATE";

    /// <summary>
    /// Gets the optional global clock tick event name accepted cleanly when no explicit transition matches.
    /// </summary>
    public string? GlobalClockEvent { get; init; } = "CLOCK";

    /// <summary>
    /// Gets the optional guard evaluated before accepting <see cref="GlobalResumeEvent"/>.
    /// </summary>
    public TransitionGuardSpec? GlobalResumeGuard { get; init; }

    /// <summary>
    /// Computes the deterministic SHA-256 hex digest of this definition's canonical JSON representation.
    /// </summary>
    /// <returns>The lowercase hexadecimal SHA-256 hash string.</returns>
    public string ComputeHash() => CompiledMachineIndex.Get(this).DefinitionHash;
}
