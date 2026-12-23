namespace AgentSdk.Statechart;

/// <summary>
/// Effect instructing the host runtime to escalate a run to a human operator.
/// </summary>
/// <param name="Reason">The escalation reason.</param>
/// <param name="StateId">The state identifier where escalation occurred, if any.</param>
public sealed record EscalateEffect(
    string Reason,
    string? StateId = null) : MachineEffect;
