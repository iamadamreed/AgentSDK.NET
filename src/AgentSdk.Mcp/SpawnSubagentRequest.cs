using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Request payload for spawning a fresh fabric subagent.
/// </summary>
/// <param name="Agent">Canonical agent package slug to execute.</param>
/// <param name="Brief">Task brief passed to the child subagent.</param>
/// <param name="ArtifactRefs">Optional artifact names referenced by the child run.</param>
/// <param name="Branch">Optional git branch for isolated workspace execution.</param>
public sealed record SpawnSubagentRequest(
    [property: JsonPropertyOrder(0)] string Agent,
    [property: JsonPropertyOrder(3)] string Brief,
    [property: JsonPropertyOrder(1)] IReadOnlyList<string>? ArtifactRefs = null,
    [property: JsonPropertyOrder(2)] string? Branch = null);
