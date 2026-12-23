namespace AgentSdk.Statechart;

/// <summary>
/// Effect instructing the host runtime to finalize the run with a terminal outcome.
/// </summary>
/// <param name="Outcome">The terminal outcome label (for example, <c>done</c> or <c>escalated</c>).</param>
/// <param name="StateId">The terminal state identifier, if any.</param>
public sealed record CompleteRunEffect(
    string Outcome,
    string? StateId = null) : MachineEffect;
