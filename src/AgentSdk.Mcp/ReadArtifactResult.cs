using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

internal sealed record ReadArtifactResult(
    [property: JsonPropertyOrder(0)] string Content,
    [property: JsonPropertyOrder(1)] string ContentType,
    [property: JsonPropertyOrder(2)] string Sha256);
