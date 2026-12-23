namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records the start or completion of an agent turn.
/// </summary>
public sealed record TurnEvent : AgentEvent
{
    /// <summary>Gets the turn identifier.</summary>
    public required string TurnId { get; init; }

    /// <summary>Gets a value indicating whether the turn has completed.</summary>
    public required bool IsCompleted { get; init; }

    /// <summary>Gets the originating prompt idempotency key.</summary>
    public string? PromptKey { get; init; }

    /// <summary>Gets the terminal turn outcome when completed.</summary>
    public TurnOutcome Outcome { get; init; }

    /// <summary>Gets the optional provider stop reason string.</summary>
    public string? StopReason { get; init; }

    /// <summary>Gets elapsed turn duration in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Gets the optional quota reset timestamp.</summary>
    public DateTimeOffset? QuotaResetAtUtc { get; init; }

    /// <summary>Gets optional validated structured JSON output returned by the turn.</summary>
    public string? StructuredOutputJson { get; init; }
}
