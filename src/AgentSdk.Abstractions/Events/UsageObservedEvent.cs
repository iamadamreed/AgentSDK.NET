using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records token usage, prompt-cache reuse metrics, and estimated USD cost for a turn or step.
/// </summary>
/// <remarks>
/// Prompt-cache writes are split by TTL tier (<see cref="CacheWrite5mTokens"/> for 5-minute ephemeral writes and
/// <see cref="CacheWrite1hTokens"/> for 1-hour writes) because providers price those tiers differently.
/// Providers that report only a combined cache-creation count populate <see cref="CacheWrite5mTokens"/>.
/// </remarks>
public sealed record UsageObservedEvent : AgentEvent
{
    /// <summary>Gets the turn identifier.</summary>
    public required string TurnId { get; init; }

    /// <summary>Gets the provider model identifier.</summary>
    public required string Model { get; init; }

    /// <summary>Gets uncached input token count.</summary>
    public ulong InputTokens { get; init; }

    /// <summary>Gets output token count.</summary>
    public ulong OutputTokens { get; init; }

    /// <summary>Gets prompt-cache read token count.</summary>
    public ulong CacheReadTokens { get; init; }

    /// <summary>Gets 5-minute ephemeral prompt-cache write token count.</summary>
    public ulong CacheWrite5mTokens { get; init; }

    /// <summary>Gets 1-hour prompt-cache write token count.</summary>
    public ulong CacheWrite1hTokens { get; init; }

    /// <summary>Gets total context window size when reported.</summary>
    public ulong ContextWindowTokens { get; init; }

    /// <summary>Gets optional estimated USD cost.</summary>
    public decimal? EstimatedCostUsd { get; init; }

    /// <summary>Gets a value indicating whether these counts represent a completed turn total.</summary>
    public bool IsTurnTotal { get; init; }

    /// <summary>
    /// Gets the prompt-cache read ratio in <c>[0, 1]</c>, or <c>0</c> when no input tokens were observed.
    /// </summary>
    [JsonIgnore]
    public double CacheReadRatio
    {
        get
        {
            ulong denom = InputTokens + CacheReadTokens + CacheWrite5mTokens + CacheWrite1hTokens;
            return denom == 0 ? 0.0 : (double)CacheReadTokens / denom;
        }
    }
}
