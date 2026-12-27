namespace AgentSdk.BehaviorTree;

/// <summary>
/// Aggregate validation report returned by <see cref="BehaviorTreeValidator.Validate"/>.
/// </summary>
/// <param name="IsValid">True when zero problems were reported.</param>
/// <param name="MaxTickStepBound">Computed static upper bound on single-tick evaluation steps.</param>
/// <param name="Problems">Ordered list of all reported validation problems.</param>
public sealed record BehaviorValidationReport(
    bool IsValid,
    int MaxTickStepBound,
    IReadOnlyList<BehaviorProblem> Problems);
