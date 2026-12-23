namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records durable admission of a client prompt, inbox delivery, or interrupt command.
/// </summary>
public sealed record SendAdmittedEvent : AgentEvent
{
    /// <summary>Gets the idempotent send correlation key.</summary>
    public required string SendKey { get; init; }

    /// <summary>Gets the command verb (<c>"prompt"</c>, <c>"inbox_delivery"</c>, or <c>"interrupt"</c>).</summary>
    public required string Verb { get; init; }

    /// <summary>Gets optional preview text.</summary>
    public string? Text { get; init; }

    /// <summary>Gets optional verified sender identity.</summary>
    public string? SenderId { get; init; }

    /// <summary>Gets the current cross-agent hop count.</summary>
    public int HopCount { get; init; }
}
