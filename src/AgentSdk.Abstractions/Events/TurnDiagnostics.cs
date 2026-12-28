namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Provider-agnostic structured diagnostics attached to a turn when fault or extended metadata is reported.
/// </summary>
public sealed record TurnDiagnostics
{
    /// <summary>Gets the optional HTTP status code reported for a provider API error.</summary>
    public int? HttpStatusCode { get; init; }

    /// <summary>Gets the optional provider error code or identifier.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Gets the optional provider error type classification.</summary>
    public string? ErrorType { get; init; }

    /// <summary>Gets the optional origin or component reported for a provider error.</summary>
    public string? ErrorOrigin { get; init; }

    /// <summary>Gets optional diagnostic or summary text reported by the provider result frame.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets optional provider-specific key-value diagnostic metadata.</summary>
    public IReadOnlyDictionary<string, string>? ProviderMetadata { get; init; }
}
