namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records a durable external wait raised by an MCP gate or subagent join.
/// </summary>
public sealed record InteractionRequestedEvent : AgentEvent
{
    /// <summary>Gets the unique interaction identifier.</summary>
    public required string InteractionId { get; init; }

    /// <summary>Gets the interaction kind (<c>"question"</c>, <c>"plan_approval"</c>, <c>"approval"</c>, or <c>"subagent_wait"</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the concise prompt or title presented to the resolver.</summary>
    public required string Title { get; init; }

    /// <summary>Gets optional structured payload JSON.</summary>
    public string? PayloadJson { get; init; }

    /// <summary>Gets optional selectable choices.</summary>
    public IReadOnlyList<InteractionOption> Options { get; init; } = [];
}
