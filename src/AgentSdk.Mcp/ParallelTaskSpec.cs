using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Describes a single child task inside a parallel subagent fan-out request.
/// </summary>
/// <param name="Agent">Canonical agent package slug to execute.</param>
/// <param name="Brief">Task brief passed to the child subagent.</param>
/// <param name="ArtifactRefs">Optional artifact names referenced by the child task.</param>
/// <param name="Fork">When <see langword="true"/>, forks the parent session instead of starting fresh.</param>
public sealed record ParallelTaskSpec(
    [property: JsonPropertyOrder(0)] string Agent,
    [property: JsonPropertyOrder(2)] string Brief,
    [property: JsonPropertyOrder(1)] IReadOnlyList<string>? ArtifactRefs = null,
    [property: JsonPropertyOrder(3)] bool Fork = false);
