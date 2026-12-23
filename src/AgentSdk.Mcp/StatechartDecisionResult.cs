namespace AgentSdk.Mcp;

/// <summary>
/// Result returned from evaluating a guarded statechart transition decision.
/// </summary>
/// <param name="Accepted">Indicates whether the transition passed all guards.</param>
/// <param name="NextState">Target state entered when accepted.</param>
/// <param name="GuardError">Error message explaining why the transition was rejected.</param>
/// <param name="LegalEvents">Legal outgoing events available from the current state.</param>
public sealed record StatechartDecisionResult(
    bool Accepted,
    string? NextState = null,
    string? GuardError = null,
    IReadOnlyList<string>? LegalEvents = null);
