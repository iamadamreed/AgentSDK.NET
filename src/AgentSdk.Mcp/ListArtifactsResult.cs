using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

internal sealed record ListArtifactsResult(
    [property: JsonPropertyOrder(0)] IReadOnlyList<ArtifactListItem> Items);
