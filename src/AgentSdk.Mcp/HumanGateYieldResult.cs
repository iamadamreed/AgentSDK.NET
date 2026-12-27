using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Result returned when a human-in-the-loop gate records a durable wait and yields the turn.
/// </summary>
/// <param name="InteractionId">Durable interaction identifier.</param>
/// <param name="Message">Human- or model-facing yield message.</param>
public sealed record HumanGateYieldResult(
    [property: JsonPropertyOrder(0)] string InteractionId,
    [property: JsonPropertyOrder(1)] string Message);
