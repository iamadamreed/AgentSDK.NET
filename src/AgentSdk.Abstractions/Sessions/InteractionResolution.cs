namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Payload submitted to resolve a pending external interaction and wake a hibernated session.
/// </summary>
public sealed record InteractionResolution
{
    /// <summary>Gets the interaction identifier to resolve.</summary>
    public required string InteractionId { get; init; }

    /// <summary>Gets the resolution outcome (<c>"selected"</c>, <c>"answered"</c>, <c>"approved"</c>, <c>"rejected"</c>, or <c>"cancelled"</c>).</summary>
    public required string Outcome { get; init; }

    /// <summary>Gets the optional chosen option identifier.</summary>
    public string? OptionId { get; init; }

    /// <summary>Gets the optional identity of the resolver.</summary>
    public string? ResolvedBy { get; init; }

    /// <summary>Gets optional feedback text or JSON payload.</summary>
    public string? FeedbackJson { get; init; }
}
