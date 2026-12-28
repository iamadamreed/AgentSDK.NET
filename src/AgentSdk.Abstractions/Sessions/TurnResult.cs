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

    /// <summary>Gets the optional provider stop reason string.</summary>
    public string? StopReason { get; init; }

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

    /// <summary>Gets the optional raw provider result subtype string.</summary>
    public string? RawSubtype { get; init; }

    /// <summary>Gets the optional provider terminal reason string.</summary>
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
