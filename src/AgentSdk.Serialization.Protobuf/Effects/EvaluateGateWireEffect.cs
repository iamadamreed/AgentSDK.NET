namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire payload requesting evaluation of a stage gate.
/// </summary>
/// <param name="GateName">The stage gate name to evaluate.</param>
/// <param name="StateId">The workflow state identifier associated with the gate evaluation.</param>
public sealed record EvaluateGateWireEffect(string GateName, string StateId);
