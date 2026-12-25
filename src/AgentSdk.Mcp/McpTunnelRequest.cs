namespace AgentSdk.Mcp;

/// <summary>
/// Tunnel request passed to <see cref="IMcpUpstreamTunnel"/> for forwarding an upstream MCP HTTP call
/// without exposing loopback capability tokens across the transport boundary.
/// </summary>
public sealed record McpTunnelRequest
{
    /// <summary>Gets the logical upstream MCP server name.</summary>
    public required string ServerName { get; init; }

    /// <summary>Gets the HTTP method (<c>"POST"</c>, <c>"GET"</c>, <c>"DELETE"</c>).</summary>
    public required string HttpMethod { get; init; }

    /// <summary>Gets the optional query string suffix.</summary>
    public string? QueryString { get; init; }

    /// <summary>Gets the content type header value.</summary>
    public string? ContentType { get; init; }

    /// <summary>Gets the Accept header value.</summary>
    public string? Accept { get; init; }

    /// <summary>Gets the bounded request payload bytes.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>Gets the caller-side tool filter applied before tunneling.</summary>
    public McpGatewayFilter? ToolFilter { get; init; }
}
