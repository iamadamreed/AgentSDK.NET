namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Policy governing how an agent may delegate work to child subagents.
/// </summary>
public sealed record SubagentPolicySpec
{
    /// <summary>Gets a value indicating whether subagent delegation is permitted.</summary>
    public bool AllowDelegation { get; init; } = true;

    /// <summary>Gets the maximum allowed delegation depth.</summary>
    public int MaxDepth { get; init; } = 2;

    /// <summary>Gets optional explicit allowlist of child agent slugs (empty permits any registered agent).</summary>
    public IReadOnlyList<string> AllowedSubagents { get; init; } = [];

    /// <summary>Gets a value indicating whether delegation across different providers is permitted.</summary>
    public bool AllowCrossModelDelegation { get; init; } = true;
}
