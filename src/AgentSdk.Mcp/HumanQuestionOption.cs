namespace AgentSdk.Mcp;

/// <summary>
/// Represents a selectable choice presented to a human during an <c>ask_human</c> gate.
/// </summary>
/// <param name="Id">Stable option identifier.</param>
/// <param name="Label">Short display label.</param>
/// <param name="Description">Optional longer explanation.</param>
public sealed record HumanQuestionOption(
    string Id,
    string Label,
    string? Description = null);
