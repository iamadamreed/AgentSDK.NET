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

    /// <summary>Gets optional final diagnostic or summary text reported on the provider result frame.</summary>
    public string? ResultText { get; init; }

    private readonly IReadOnlyList<string> _errors = [];

    /// <summary>Gets optional error messages reported by the provider for this turn.</summary>
    public IReadOnlyList<string> Errors
    {
        get => _errors;
        init => _errors = value ?? [];
    }

    /// <summary>Gets the optional provider-reported number of model turns executed within this turn.</summary>
    public int? NumTurns { get; init; }

    /// <summary>Gets the optional provider-reported API duration in milliseconds.</summary>
    public long? DurationApiMs { get; init; }

    /// <summary>Gets the optional raw provider result subtype string (for example <c>"success"</c> or <c>"error_max_turns"</c>).</summary>
    public string? RawSubtype { get; init; }

    /// <summary>Gets the optional provider terminal reason string (for example <c>"api_error"</c>).</summary>
    public string? TerminalReason { get; init; }

    /// <summary>Gets the optional HTTP status code reported on a provider API error.</summary>
    public int? ApiErrorStatus { get; init; }

    /// <summary>Gets the optional provider API error type string.</summary>
    public string? ApiErrorType { get; init; }

    /// <summary>Gets the optional provider API error origin string.</summary>
    public string? ApiErrorOrigin { get; init; }

    /// <summary>Gets the optional provider API error code or identifier.</summary>
    public string? ApiError { get; init; }

    /// <summary>Gets the optional count of provider safety stops encountered during the turn.</summary>
    public int? SafetyStops { get; init; }
}
