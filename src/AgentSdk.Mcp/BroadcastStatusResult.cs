using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Result returned when an agent publishes a status snapshot via <c>broadcast_status</c>.
/// </summary>
/// <param name="Status">Published status token.</param>
/// <param name="PublishedAtUtc">UTC timestamp when the status snapshot was persisted.</param>
public sealed record BroadcastStatusResult(
    [property: JsonPropertyOrder(1)] string Status,
    [property: JsonPropertyOrder(0)] DateTimeOffset PublishedAtUtc);
