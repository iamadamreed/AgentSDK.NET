namespace AgentSdk.Statechart;

/// <summary>
/// Immutable runtime snapshot of a statechart instance.
/// </summary>
public sealed record MachineState
{
    /// <summary>
    /// Gets the set of currently active leaf state identifiers.
    /// </summary>
    public required IReadOnlySet<string> ActiveLeafIds { get; init; }

    /// <summary>
    /// Gets recorded shallow history mappings from composite state identifier to direct active child identifiers.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> ShallowHistory { get; init; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    /// <summary>
    /// Gets recorded deep history mappings from composite state identifier to active leaf identifiers.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> DeepHistory { get; init; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the current extended machine context.
    /// </summary>
    public required MachineContext Context { get; init; }

    /// <summary>
    /// Gets a value indicating whether all active leaf states are terminal final states.
    /// </summary>
    public bool IsCompleted { get; init; }

    /// <summary>
    /// Gets the identifier or composite key from which the machine was globally parked, if parked.
    /// </summary>
    public string? ParkedFromStateId { get; init; }

    /// <summary>
    /// Gets the identifier of the <see cref="MachineDefinition"/> that produced this state snapshot.
    /// </summary>
    public string? DefinitionId { get; init; }

    /// <summary>
    /// Gets the version of the <see cref="MachineDefinition"/> that produced this state snapshot.
    /// </summary>
    public string? DefinitionVersion { get; init; }

    /// <summary>
    /// Gets the SHA-256 canonical JSON hash of the <see cref="MachineDefinition"/> that produced this state snapshot.
    /// </summary>
    public string? StateHash { get; init; }
}
