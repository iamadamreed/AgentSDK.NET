namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Per-turn delivery options for sending prompts to an <see cref="IAgentSession"/>.
/// </summary>
public sealed record SendOptions
{
    /// <summary>Gets an optional idempotency key; a new key is generated when omitted.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Gets the optional verified sender identifier.</summary>
    public string? SenderId { get; init; }

    /// <summary>Gets the cross-agent hop count.</summary>
    public int HopCount { get; init; }

    /// <summary>Gets an optional per-turn timeout.</summary>
    public TimeSpan? Timeout { get; init; }
}
