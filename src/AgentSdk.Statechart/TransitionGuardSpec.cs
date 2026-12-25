namespace AgentSdk.Statechart;

/// <summary>
/// Declarative guard conditions that must all hold before a transition is taken.
/// </summary>
public sealed record TransitionGuardSpec
{
    /// <summary>
    /// Gets the exclusive upper bound on the retry counter (<c>currentRetry &lt; MaxRetries</c>).
    /// </summary>
    public int? MaxRetries { get; init; }

    /// <summary>
    /// Gets the retry counter key evaluated against <see cref="MaxRetries"/>.
    /// </summary>
    public string? RetryCounterKey { get; init; }

    /// <summary>
    /// Gets the inclusive minimum remaining budget in USD required to take the transition.
    /// </summary>
    public decimal? MinRemainingBudgetUsd { get; init; }

    /// <summary>
    /// Gets the artifact names that must be present in the machine context.
    /// </summary>
    public IReadOnlyList<string> RequiredArtifacts { get; init; } = [];

    /// <summary>
    /// Gets the stage gate names that must have passed in the machine context.
    /// </summary>
    public IReadOnlyList<string> RequiredPassedGates { get; init; } = [];

    /// <summary>
    /// Gets the optional name of a custom guard predicate registered with the engine.
    /// </summary>
    public string? CustomGuardName { get; init; }

    /// <summary>
    /// Gets the optional actor role required on <see cref="MachineInput.By"/> (for example <c>"owner"</c> or <c>"operator"</c>).
    /// When set to <c>"owner"</c> and <c>Variables["owner"]</c> is defined in context, <see cref="MachineInput.By"/> must match it.
    /// </summary>
    public string? RequiredActorRole { get; init; }
}
