using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Represents a selectable choice presented to a human during an <c>ask_human</c> gate.
/// </summary>
/// <param name="Id">Stable option identifier.</param>
/// <param name="Label">Short display label.</param>
/// <param name="Description">Optional longer explanation.</param>
public sealed record HumanQuestionOption(
    [property: JsonPropertyOrder(1)] string Id,
    [property: JsonPropertyOrder(2)] string Label,
    [property: JsonPropertyOrder(0)] string? Description = null);
