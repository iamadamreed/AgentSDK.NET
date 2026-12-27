namespace AgentSdk.BehaviorTree;

/// <summary>
/// Aggregate report produced by <see cref="BehaviorTreeSimulator.Simulate"/>.
/// </summary>
/// <param name="AllPassed">True when every simulation case passed.</param>
/// <param name="Results">Per-case results in input order.</param>
public sealed record BehaviorSimulationReport(
    bool AllPassed,
    IReadOnlyList<BehaviorSimulationCaseResult> Results);
