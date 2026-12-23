namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records resolution of a pending external interaction.
/// </summary>
public sealed record InteractionResolvedEvent : AgentEvent
{
    /// <summary>Gets the interaction identifier being resolved.</summary>
    public required string InteractionId { get; init; }

    /// <summary>Gets the resolution outcome (<c>"selected"</c>, <c>"answered"</c>, <c>"approved"</c>, <c>"rejected"</c>, or <c>"cancelled"</c>).</summary>
    public required string Outcome { get; init; }

    /// <summary>Gets the optional selected option identifier.</summary>
    public string? OptionId { get; init; }

    /// <summary>Gets the optional identity of the resolver.</summary>
    public string? ResolvedBy { get; init; }

    /// <summary>Gets optional feedback text or JSON payload.</summary>
    public string? FeedbackJson { get; init; }
}
