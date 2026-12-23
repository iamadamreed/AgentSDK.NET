namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Volatile stream coordination event emitted with <see cref="AgentEvent.Sequence"/> equal to <c>0</c>.
/// </summary>
public sealed record FlowControlEvent : AgentEvent
{
    /// <summary>Gets the flow control kind (<c>"heartbeat"</c>, <c>"replay_complete"</c>, <c>"resync_required"</c>, or <c>"evicted"</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the current durable head sequence number.</summary>
    public ulong HeadSequence { get; init; }

    /// <summary>Gets optional explanatory detail.</summary>
    public string? Detail { get; init; }
}
