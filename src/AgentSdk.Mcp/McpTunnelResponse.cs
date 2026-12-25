namespace AgentSdk.Mcp;

/// <summary>
/// Response frame emitted by <see cref="IMcpUpstreamTunnel"/>.
/// </summary>
public sealed record McpTunnelResponse
{
    /// <summary>Gets the HTTP status code.</summary>
    public required int StatusCode { get; init; }

    /// <summary>Gets the response content type header value.</summary>
    public string? ContentType { get; init; }

    /// <summary>Gets the response payload bytes.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }
}
