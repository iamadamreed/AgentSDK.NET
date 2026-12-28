using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;

namespace AgentSdk.Capabilities.Materialization;

/// <summary>
/// Inputs required to materialize an isolated, provider-specific session capability bundle.
/// Never references a target git working directory so repositories remain clean.
/// </summary>
public sealed record BundleMaterializationRequest
{
    /// <summary>Gets the target harness provider.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the isolated per-session configuration directory root.</summary>
    public required string ConfigDirectory { get; init; }

    /// <summary>Gets the primary agent definition for the session.</summary>
    public required AgentPackage Agent { get; init; }

    /// <summary>Gets the canonical skill packages to stage onto disk.</summary>
    public IReadOnlyList<SkillPackage> Skills { get; init; } = [];

    /// <summary>Gets the canonical MCP server definitions attached to the session.</summary>
    public IReadOnlyList<CanonicalMcpServer> McpServers { get; init; } = [];

    /// <summary>
    /// Gets optional loopback <c>McpGateway</c> Streamable HTTP endpoints keyed by MCP server name
    /// so external HTTP/SSE servers avoid plaintext secrets and SSE incompatibilities.
    /// </summary>
    public IReadOnlyDictionary<string, Uri> GatewayEndpoints { get; init; }
        = new Dictionary<string, Uri>(StringComparer.Ordinal);

    /// <summary>Gets optional delegated subagent definitions compiled into the bundle.</summary>
    public IReadOnlyList<AgentPackage> Subagents { get; init; } = [];

    /// <summary>Gets optional additional MCP server names (for example worker or per-session custom servers) included in tool policy compilation.</summary>
    public IReadOnlyList<string> AdditionalMcpServerNames { get; init; } = [];
}
