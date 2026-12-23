namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Aggregated token usage and prompt-cache reuse summary for a turn.
/// </summary>
/// <remarks>
/// <see cref="CacheWriteTokens"/> combines both 5-minute and 1-hour cache-creation buckets reported on
/// <see cref="AgentSdk.Abstractions.Events.UsageObservedEvent"/>.
/// </remarks>
public sealed record TurnUsage
{
    /// <summary>Gets total uncached input tokens.</summary>
    public ulong InputTokens { get; init; }

    /// <summary>Gets total output tokens.</summary>
    public ulong OutputTokens { get; init; }

    /// <summary>Gets total prompt-cache read tokens.</summary>
    public ulong CacheReadTokens { get; init; }

    /// <summary>Gets total prompt-cache write tokens.</summary>
    public ulong CacheWriteTokens { get; init; }

    /// <summary>Gets estimated USD cost when reported.</summary>
    public decimal? EstimatedCostUsd { get; init; }

    /// <summary>Gets the cache-read ratio in <c>[0, 1]</c>.</summary>
    public double CacheReadRatio
    {
        get
        {
            ulong denom = InputTokens + CacheReadTokens + CacheWriteTokens;
            return denom == 0 ? 0.0 : (double)CacheReadTokens / denom;
        }
    }
}
