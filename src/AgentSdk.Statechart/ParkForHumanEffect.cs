namespace AgentSdk.Statechart;

/// <summary>
/// Effect instructing the host runtime to hibernate the run and await human input or resume.
/// </summary>
/// <param name="Reason">The reason the run was parked.</param>
/// <param name="ResumeStateId">The state identifier from which the run was parked, if known.</param>
public sealed record ParkForHumanEffect(
    string Reason,
    string? ResumeStateId = null) : MachineEffect;
