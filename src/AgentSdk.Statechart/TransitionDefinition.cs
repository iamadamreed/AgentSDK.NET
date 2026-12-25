namespace AgentSdk.Statechart;

/// <summary>
/// Defines a guarded, effect-producing transition between two states in a statechart.
/// </summary>
public sealed record TransitionDefinition
{
    /// <summary>
    /// Gets the event name that triggers this transition.
    /// </summary>
    public required string EventName { get; init; }

    /// <summary>
    /// Gets the source state identifier.
    /// </summary>
    public required string SourceStateId { get; init; }

    /// <summary>
    /// Gets the target state identifier.
    /// </summary>
    public required string TargetStateId { get; init; }

    /// <summary>
    /// Gets the optional guard specification evaluated before accepting the transition.
    /// </summary>
    public TransitionGuardSpec? Guard { get; init; }

    /// <summary>
    /// Gets the optional retry counter key incremented when the transition is taken.
    /// </summary>
    public string? IncrementRetryKey { get; init; }

    /// <summary>
    /// Gets the optional stage gate name marked as passed when the transition is taken.
    /// </summary>
    public string? MarkGatePassed { get; init; }

    /// <summary>
    /// Gets a value indicating whether all previously passed gates are cleared when the transition is taken.
    /// </summary>
    public bool ClearPassedGates { get; init; }

    /// <summary>
    /// Gets the optional artifact name added to the context when the transition is taken.
    /// </summary>
    public string? RequiredArtifactAdded { get; init; }

    /// <summary>
    /// Gets the optional budget cost in USD deducted when the transition is taken.
    /// </summary>
    public decimal? BudgetCostUsd { get; init; }

    /// <summary>
    /// Gets the effects emitted when the transition is taken.
    /// </summary>
    public IReadOnlyList<MachineEffect> Effects { get; init; } = [];
}
