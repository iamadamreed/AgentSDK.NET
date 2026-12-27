namespace AgentSdk.BehaviorTree;

/// <summary>
/// Outcome of running a single <see cref="BehaviorSimulationCase"/>.
/// </summary>
/// <param name="Name">Case name.</param>
/// <param name="Passed">True when all assertions succeeded.</param>
/// <param name="FailureReason">Human-readable failure explanation when <paramref name="Passed"/> is false.</param>
/// <param name="FinalState">Final immutable state reached after replaying all inputs.</param>
/// <param name="TotalEffects">Total number of pure effects emitted across start and all steps.</param>
public sealed record BehaviorSimulationCaseResult(
    string Name,
    bool Passed,
    string? FailureReason,
    BehaviorState FinalState,
    int TotalEffects);
