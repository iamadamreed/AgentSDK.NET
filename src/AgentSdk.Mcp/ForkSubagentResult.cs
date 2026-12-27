using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Result returned after forking the parent session onto an isolated branch.
/// </summary>
/// <param name="ChildSessionId">Identifier of the forked child session.</param>
public sealed record ForkSubagentResult(
    [property: JsonPropertyOrder(0)] string ChildSessionId);
