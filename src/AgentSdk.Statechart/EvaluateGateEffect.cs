namespace AgentSdk.Statechart;

/// <summary>
/// Effect instructing the host runtime to execute an external stage gate evaluation.
/// </summary>
/// <param name="GateName">The name of the stage gate to evaluate.</param>
/// <param name="StateId">The state identifier associated with the gate check.</param>
public sealed record EvaluateGateEffect(
    string GateName,
    string StateId) : MachineEffect;
