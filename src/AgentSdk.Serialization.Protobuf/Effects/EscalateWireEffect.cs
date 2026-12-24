namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire payload requesting escalation of the current workflow run.
/// </summary>
/// <param name="Reason">The human-readable escalation reason.</param>
/// <param name="StateId">Optional workflow state identifier where escalation occurred.</param>
public sealed record EscalateWireEffect(string Reason, string? StateId = null);
