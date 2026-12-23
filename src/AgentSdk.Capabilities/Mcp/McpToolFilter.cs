namespace AgentSdk.Capabilities.Mcp;

/// <summary>
/// Per-agent allow/deny filter applied to tools exposed by an attached MCP server.
/// </summary>
/// <param name="AllowedTools">Optional allowlist of tool names exposed from the server.</param>
/// <param name="DeniedTools">Optional denylist of tool names blocked from the server.</param>
public sealed record McpToolFilter(
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DeniedTools = null);
