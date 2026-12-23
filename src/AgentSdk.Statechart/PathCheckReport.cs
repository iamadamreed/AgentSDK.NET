namespace AgentSdk.Statechart;

/// <summary>
/// Aggregated result produced by static breadth-first statechart verification.
/// </summary>
/// <param name="IsValid">True when no violations were discovered.</param>
/// <param name="ExploredStates">The total number of distinct reachable configurations explored.</param>
/// <param name="Violations">The ordered list of discovered violations.</param>
public sealed record PathCheckReport(
    bool IsValid,
    int ExploredStates,
    IReadOnlyList<PathCheckViolation> Violations);
