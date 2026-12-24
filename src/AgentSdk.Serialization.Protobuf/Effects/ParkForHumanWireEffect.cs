namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire payload requesting execution to pause for human input.
/// </summary>
/// <param name="Reason">The human-readable reason for parking.</param>
/// <param name="ResumeStateId">Optional workflow state identifier to enter once resumed.</param>
public sealed record ParkForHumanWireEffect(string Reason, string? ResumeStateId = null);
