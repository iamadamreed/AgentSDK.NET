namespace AgentSdk.Mcp;

/// <summary>
/// Security and resource limit options for <see cref="McpGateway"/> and <see cref="WorkerMcpServer"/>.
/// </summary>
public sealed record McpGatewayOptions
{
    /// <summary>
    /// Default maximum HTTP request and response body size in bytes (4 MiB).
    /// </summary>
    public const int DefaultMaxRequestBodyBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Gets a value indicating whether loopback upstream endpoints (<c>127.0.0.0/8</c>, <c>::1</c>) are permitted.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowLoopbackUpstreams { get; init; }

    /// <summary>
    /// Gets the maximum allowed HTTP request and response body size in bytes.
    /// Defaults to <see cref="DefaultMaxRequestBodyBytes"/> (4 MiB).
    /// </summary>
    public int MaxRequestBodyBytes { get; init; } = DefaultMaxRequestBodyBytes;
}
