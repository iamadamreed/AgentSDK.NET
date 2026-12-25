namespace AgentSdk.Mcp;

/// <summary>
/// Optional transport abstraction allowing <see cref="McpGateway"/> to forward requests over Core NATS
/// or another zero-port fabric instead of direct HTTP.
/// </summary>
public interface IMcpUpstreamTunnel
{
    /// <summary>Sends a unary JSON/HTTP MCP request and awaits a single response.</summary>
    /// <param name="request">The tunnel request payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The upstream response payload.</returns>
    Task<McpTunnelResponse> SendUnaryAsync(McpTunnelRequest request, CancellationToken ct = default);

    /// <summary>Sends a streaming (SSE / chunked) MCP request and yields framed responses.</summary>
    /// <param name="request">The tunnel request payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Async stream of response frames.</returns>
    IAsyncEnumerable<McpTunnelResponse> SendStreamingAsync(McpTunnelRequest request, CancellationToken ct = default);
}
