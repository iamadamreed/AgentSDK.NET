using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Result returned after spawning a fresh fabric subagent.
/// </summary>
/// <param name="ChildRunId">Identifier of the child run.</param>
/// <param name="SessionId">Identifier of the child session.</param>
public sealed record SpawnSubagentResult(
    [property: JsonPropertyOrder(0)] string ChildRunId,
    [property: JsonPropertyOrder(1)] string SessionId);
