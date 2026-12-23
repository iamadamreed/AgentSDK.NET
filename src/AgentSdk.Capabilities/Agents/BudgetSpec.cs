namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Optional resource and cost limits attached to an agent package.
/// </summary>
public sealed record BudgetSpec
{
    /// <summary>Gets the maximum estimated cost in USD.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>Gets the maximum number of turns allowed.</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Gets the maximum wall-clock duration allowed.</summary>
    public TimeSpan? MaxWallTime { get; init; }

    /// <summary>Gets the maximum input tokens allowed.</summary>
    public ulong? MaxInputTokens { get; init; }

    /// <summary>Gets the maximum output tokens allowed.</summary>
    public ulong? MaxOutputTokens { get; init; }
}
