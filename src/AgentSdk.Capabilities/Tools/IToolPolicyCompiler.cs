using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Compiles canonical <see cref="ToolPolicySpec"/> definitions into provider-specific launch policies
/// and normalizes raw vendor tool names into canonical classifications.
/// </summary>
public interface IToolPolicyCompiler
{
    /// <summary>
    /// Compiles a canonical tool policy into deterministic launch allow/deny lists for the specified provider.
    /// </summary>
    /// <param name="provider">The target harness provider.</param>
    /// <param name="policy">The canonical tool policy to compile.</param>
    /// <param name="extraAllowedShellPrefixes">Optional additional shell command prefixes granted by skills.</param>
    /// <param name="mcpServerNames">Optional logical MCP server names attached to the session.</param>
    /// <returns>The compiled, lexicographically sorted launch tool policy.</returns>
    CompiledLaunchToolPolicy Compile(
        AgentProviderId provider,
        ToolPolicySpec policy,
        IReadOnlyList<string>? extraAllowedShellPrefixes = null,
        IReadOnlyList<string>? mcpServerNames = null);

    /// <summary>
    /// Maps a raw provider-specific tool name to its canonical runtime permission kind.
    /// </summary>
    /// <param name="provider">The harness provider that emitted the tool name.</param>
    /// <param name="rawToolName">The raw vendor tool name.</param>
    /// <returns>The canonical tool kind, or <see cref="CanonicalToolKind.Unknown"/> if unrecognized.</returns>
    CanonicalToolKind MapRawToolName(AgentProviderId provider, string rawToolName);

    /// <summary>
    /// Maps a <see cref="CanonicalToolKind"/> to its corresponding <see cref="ToolCapability"/>.
    /// </summary>
    /// <param name="kind">The canonical tool kind.</param>
    /// <returns>The matching capability, or <see langword="null"/> for <see cref="CanonicalToolKind.Unknown"/>.</returns>
    ToolCapability? MapToCapability(CanonicalToolKind kind);
}
