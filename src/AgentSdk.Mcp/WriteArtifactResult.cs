using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

internal sealed record WriteArtifactResult(
    [property: JsonPropertyOrder(0)] string ArtifactId,
    [property: JsonPropertyOrder(1)] long Bytes,
    [property: JsonPropertyOrder(2)] string Sha256);
