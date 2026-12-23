using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Canonical, provider-agnostic agent definition executed identically across harnesses
/// as either a primary session agent or a delegated subagent.
/// </summary>
public sealed record AgentPackage
{
    /// <summary>Gets the unique lowercase hyphenated agent slug (e.g. <c>dotnet-expert</c>).</summary>
    public required string Slug { get; init; }

    /// <summary>Gets the agent version or content hash.</summary>
    public required string Version { get; init; }

    /// <summary>Gets the human-readable display name.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Gets the concise agent purpose description.</summary>
    public required string Description { get; init; }

    /// <summary>Gets the system prompt snapshot frozen verbatim at session start.</summary>
    public required string SystemPrompt { get; init; }

    /// <summary>Gets the model selection intent.</summary>
    public required ModelIntent Model { get; init; }

    /// <summary>Gets logical skill names attached to this agent.</summary>
    public IReadOnlyList<string> Skills { get; init; } = [];

    /// <summary>Gets logical MCP server names attached to this agent.</summary>
    public IReadOnlyList<string> McpServers { get; init; } = [];

    /// <summary>Gets optional per-server MCP tool filters keyed by MCP server name.</summary>
    public IReadOnlyDictionary<string, McpToolFilter> McpToolFilters { get; init; }
        = new Dictionary<string, McpToolFilter>(StringComparer.Ordinal);

    /// <summary>Gets enabled SDK tool pack identifiers.</summary>
    public IReadOnlyList<string> SdkToolPacks { get; init; } = ["artifacts", "human_gates"];

    /// <summary>Gets the canonical tool permission policy.</summary>
    public required ToolPolicySpec Tools { get; init; }

    /// <summary>Gets subagent delegation settings.</summary>
    public SubagentPolicySpec Subagents { get; init; } = new();

    /// <summary>Gets budget and resource limits.</summary>
    public BudgetSpec Budgets { get; init; } = new();

    /// <summary>Gets host CLI toolchains required to run this agent.</summary>
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];

    /// <summary>Gets worker placement tags required to schedule this agent.</summary>
    public IReadOnlyList<string> PlacementTags { get; init; } = [];

    /// <summary>Gets an optional JSON Schema constraining structured final output.</summary>
    public string? OutputJsonSchema { get; init; }
}
