namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire payload requesting completion of the enclosing workflow run.
/// </summary>
/// <param name="Outcome">The terminal outcome label for the run.</param>
/// <param name="StateId">Optional terminal workflow state identifier.</param>
public sealed record CompleteRunWireEffect(string Outcome, string? StateId = null);
