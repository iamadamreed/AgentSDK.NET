namespace AgentSdk.Capabilities.Mcp;

/// <summary>
/// Canonical MCP server accessed over the Streamable HTTP transport.
/// </summary>
public sealed record StreamableHttpMcpServer : CanonicalMcpServer
{
    /// <summary>Gets the Streamable HTTP endpoint URI.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>Gets non-secret static HTTP headers sent to the endpoint.</summary>
    public IReadOnlyDictionary<string, string> StaticHeaders { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
}
