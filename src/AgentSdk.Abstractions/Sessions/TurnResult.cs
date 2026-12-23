using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Final result returned when an agent turn completes or yields.
/// </summary>
public sealed record TurnResult
{
    /// <summary>Gets the owning session identifier.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Gets the turn identifier.</summary>
    public required string TurnId { get; init; }

    /// <summary>Gets the idempotency send key associated with this turn.</summary>
    public required string SendKey { get; init; }

    /// <summary>Gets the terminal turn outcome.</summary>
    public required TurnOutcome Outcome { get; init; }

    /// <summary>Gets concatenated assistant output text.</summary>
    public required string ResponseText { get; init; }

    /// <summary>Gets optional structured JSON output.</summary>
    public string? StructuredOutputJson { get; init; }

    /// <summary>Gets elapsed turn duration in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Gets aggregated token usage observed during the turn.</summary>
    public TurnUsage Usage { get; init; } = new();

    /// <summary>Gets pending external interactions if the turn yielded.</summary>
    public IReadOnlyList<PendingInteraction> PendingInteractions { get; init; } = [];
}
