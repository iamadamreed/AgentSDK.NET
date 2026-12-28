namespace AgentSdk.Mcp;

/// <summary>
/// Optional behavioral hints and display metadata describing an MCP tool to clients.
/// </summary>
/// <param name="Title">Optional human-readable title for the tool.</param>
/// <param name="ReadOnlyHint">Indicates whether the tool does not modify its environment.</param>
/// <param name="DestructiveHint">Indicates whether the tool can perform destructive updates to its environment.</param>
/// <param name="IdempotentHint">Indicates whether calling the tool repeatedly with the same arguments has no additional effect.</param>
/// <param name="OpenWorldHint">Indicates whether the tool can interact with external entities outside a closed environment.</param>
public sealed record McpToolAnnotations(
    string? Title = null,
    bool? ReadOnlyHint = null,
    bool? DestructiveHint = null,
    bool? IdempotentHint = null,
    bool? OpenWorldHint = null);
