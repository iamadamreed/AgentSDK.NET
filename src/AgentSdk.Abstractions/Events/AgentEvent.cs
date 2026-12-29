using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Base polymorphic event emitted by session actors and harness drivers.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(SessionStateChangedEvent), "state")]
[JsonDerivedType(typeof(TurnEvent), "turn")]
[JsonDerivedType(typeof(TranscriptItemEvent), "item")]
[JsonDerivedType(typeof(ContentDeltaEvent), "delta")]
[JsonDerivedType(typeof(InteractionRequestedEvent), "interaction_requested")]
[JsonDerivedType(typeof(InteractionResolvedEvent), "interaction_resolved")]
[JsonDerivedType(typeof(SendAdmittedEvent), "send_admitted")]
[JsonDerivedType(typeof(UsageObservedEvent), "usage")]
[JsonDerivedType(typeof(QuotaObservedEvent), "quota")]
[JsonDerivedType(typeof(AgentProcessEvent), "agent_proc")]
[JsonDerivedType(typeof(NoticeEvent), "notice")]
[JsonDerivedType(typeof(FlowControlEvent), "flow")]
[JsonDerivedType(typeof(BackgroundTasksChangedEvent), "background_tasks")]
[JsonDerivedType(typeof(UnknownAgentEvent), "unknown")]
public abstract record AgentEvent
{
    /// <summary>Gets the owning session identifier.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Gets the 1-based durable sequence number, or <c>0</c> for volatile live-only events.</summary>
    public ulong Sequence { get; init; }

    /// <summary>Gets the durable journal epoch identifier.</summary>
    public required string JournalEpoch { get; init; }

    /// <summary>Gets the worker host epoch.</summary>
    public ulong WorkerEpoch { get; init; }

    /// <summary>Gets the monotonic agent process epoch.</summary>
    public ulong AgentEpoch { get; init; }

    /// <summary>Gets the source stdout line number when originated from a harness process.</summary>
    public ulong SourceLine { get; init; }

    /// <summary>Gets the UTC timestamp when the source event occurred.</summary>
    public DateTimeOffset SourceTimestampUtc { get; init; }

    /// <summary>Gets the UTC timestamp when the event was published.</summary>
    public DateTimeOffset PublishedAtUtc { get; init; }

    /// <summary>Gets the deterministic idempotency identifier.</summary>
    public required string EventId { get; init; }
}
