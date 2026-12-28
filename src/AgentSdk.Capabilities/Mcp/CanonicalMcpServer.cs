using System.Text.Json.Serialization;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Mcp;

/// <summary>
/// Base polymorphic definition for a provider-agnostic MCP server registration.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "transport")]
[JsonDerivedType(typeof(StdioMcpServer), "stdio")]
[JsonDerivedType(typeof(StreamableHttpMcpServer), "http")]
[JsonDerivedType(typeof(LegacySseMcpServer), "sse")]
public abstract record CanonicalMcpServer
{
    /// <summary>Gets the logical MCP server name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets symbolic credential references resolved outside materialized configs.</summary>
    public IReadOnlyList<CredentialRef> Credentials { get; init; } = [];

    /// <summary>Gets host CLI toolchains required by this MCP server.</summary>
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];

    /// <summary>Gets a value indicating whether providers supporting deferred tool search should eagerly load this server's tools.</summary>
    public bool AlwaysLoad { get; init; }
}
