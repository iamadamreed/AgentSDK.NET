using AgentSdk.Abstractions.Harness;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Materialization;

/// <summary>
/// Output of <see cref="IBundleMaterializer.MaterializeAsync"/> describing the staged bundle,
/// resolved MCP configurations, and compiled launch tool policy.
/// </summary>
/// <param name="Bundle">The staged isolated session bundle descriptor.</param>
/// <param name="McpServers">Resolved MCP server configurations sorted lexicographically by name.</param>
/// <param name="ToolPolicy">Compiled launch-time allow/deny tool policy for the target provider.</param>
public sealed record BundleMaterializationResult(
    MaterializedBundle Bundle,
    IReadOnlyList<McpServerConfig> McpServers,
    CompiledLaunchToolPolicy ToolPolicy);
