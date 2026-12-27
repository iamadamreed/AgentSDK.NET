namespace AgentSdk.BehaviorTree;

/// <summary>
/// Diagnostic finding emitted by <see cref="BehaviorTreeValidator"/>.
/// </summary>
/// <param name="Code">Stable diagnostic identifier (for example <c>"AGBT007"</c>).</param>
/// <param name="Address">Canonical tree address or node identifier where the problem was detected.</param>
/// <param name="Message">Human-readable description of the violation.</param>
public sealed record BehaviorProblem(string Code, string Address, string Message);
