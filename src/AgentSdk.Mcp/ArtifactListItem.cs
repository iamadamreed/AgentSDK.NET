using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

internal sealed record ArtifactListItem(
    [property: JsonPropertyOrder(0)] long Bytes,
    [property: JsonPropertyOrder(1)] string ContentType,
    [property: JsonPropertyOrder(2)] string? CreatedBy,
    [property: JsonPropertyOrder(3)] string Name,
    [property: JsonPropertyOrder(4)] string Sha256);
