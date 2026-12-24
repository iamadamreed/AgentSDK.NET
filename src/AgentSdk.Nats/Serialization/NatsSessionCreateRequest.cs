namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Flat, AOT-friendly RPC request payload for creating or re-opening a distributed session.
/// </summary>
public sealed record NatsSessionCreateRequest
{
    /// <summary>Gets an optional explicit session identifier.</summary>
    public string? SessionId { get; init; }

    /// <summary>Gets an optional canonical agent slug.</summary>
    public string? AgentSlug { get; init; }

    /// <summary>Gets an optional preferred harness provider identifier.</summary>
    public string? PreferredProvider { get; init; }

    /// <summary>Gets an optional preferred sticky account identifier.</summary>
    public string? PreferredAccountId { get; init; }

    /// <summary>Gets an optional workspace working directory path.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets an optional initiating client identifier.</summary>
    public string? ClientId { get; init; }

    /// <summary>Gets optional key-value metadata associated with the session.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
