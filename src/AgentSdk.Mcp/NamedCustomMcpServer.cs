namespace AgentSdk.Mcp;

/// <summary>
/// Defines a named per-session custom MCP server exposed at <c>/mcp-custom/{token}/{serverName}</c>.
/// </summary>
public sealed record NamedCustomMcpServer
{
    /// <summary>Unique logical name for the custom MCP server within the session.</summary>
    public required string Name { get; init; }

    /// <summary>Custom tools exposed by this named server.</summary>
    public IReadOnlyList<ICustomMcpTool> Tools { get; init; } = [];

    /// <summary>Indicates whether the host should eagerly load this server.</summary>
    public bool AlwaysLoad { get; init; }
}
