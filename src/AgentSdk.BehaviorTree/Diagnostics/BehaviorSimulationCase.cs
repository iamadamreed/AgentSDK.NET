namespace AgentSdk.BehaviorTree;

/// <summary>
/// Golden simulation test case replayed deterministically by <see cref="BehaviorTreeSimulator"/>.
/// </summary>
/// <param name="Name">Case name reported in results.</param>
/// <param name="Inputs">Ordered sequence of input events fed to the reducer.</param>
/// <param name="ExpectedTerminalOutcome">Optional expected <see cref="BehaviorState.TerminalOutcome"/>.</param>
/// <param name="ExpectedActiveLeaves">Optional expected active leaf identifiers (order-insensitive).</param>
/// <param name="ExpectedPassedGates">Optional expected passed gate names (order-insensitive).</param>
public sealed record BehaviorSimulationCase(
    string Name,
    IReadOnlyList<BehaviorInput> Inputs,
    string? ExpectedTerminalOutcome = null,
    IReadOnlyList<string>? ExpectedActiveLeaves = null,
    IReadOnlyList<string>? ExpectedPassedGates = null);
