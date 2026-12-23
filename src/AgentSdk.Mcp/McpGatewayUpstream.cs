using AgentSdk.Abstractions.Harness;

namespace AgentSdk.Mcp;

/// <summary>
/// Configures an upstream external MCP server proxied through <see cref="McpGateway"/>.
/// </summary>
public sealed record McpGatewayUpstream
{
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Logical server name used in the gateway route path.</summary>
    public required string Name { get; init; }

    /// <summary>Upstream HTTP or SSE endpoint URI.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>Upstream transport protocol (<see cref="McpTransportKind.StreamableHttp"/> or <see cref="McpTransportKind.LegacySse"/>).</summary>
    public McpTransportKind Transport { get; init; } = McpTransportKind.StreamableHttp;

    /// <summary>Maps outbound HTTP header names to logical credential keys resolved via <see cref="Abstractions.Security.ICredentialResolver"/>.</summary>
    public IReadOnlyDictionary<string, string> CredentialHeaders { get; init; } = EmptyHeaders;

    /// <summary>Maps outbound static non-secret HTTP header names to their values.</summary>
    public IReadOnlyDictionary<string, string> StaticHeaders { get; init; } = EmptyHeaders;

    /// <summary>Optional tool allowlist/denylist enforced on <c>tools/list</c> and <c>tools/call</c>.</summary>
    public McpGatewayFilter? ToolFilter { get; init; }
}
