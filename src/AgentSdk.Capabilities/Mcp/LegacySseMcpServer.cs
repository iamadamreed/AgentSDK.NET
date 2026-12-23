namespace AgentSdk.Capabilities.Mcp;

/// <summary>
/// Canonical MCP server accessed over the legacy Server-Sent Events transport.
/// </summary>
public sealed record LegacySseMcpServer : CanonicalMcpServer
{
    /// <summary>Gets the legacy SSE endpoint URI.</summary>
    public required Uri SseEndpoint { get; init; }

    /// <summary>Gets non-secret static HTTP headers sent to the endpoint.</summary>
    public IReadOnlyDictionary<string, string> StaticHeaders { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
}
