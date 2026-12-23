namespace AgentSdk.Statechart;

/// <summary>
/// Immutable extended context tracked across statechart transitions.
/// </summary>
public sealed record MachineContext
{
    /// <summary>
    /// Gets the retry counter values keyed by counter name.
    /// </summary>
    public IReadOnlyDictionary<string, int> RetryCounts { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the set of stage gate names that have passed.
    /// </summary>
    public IReadOnlySet<string> PassedGates { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the set of artifact names currently present.
    /// </summary>
    public IReadOnlySet<string> PresentArtifacts { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the remaining budget in USD available to the machine.
    /// </summary>
    public decimal RemainingBudgetUsd { get; init; }

    /// <summary>
    /// Gets arbitrary string variables carried in machine context.
    /// </summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
