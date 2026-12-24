using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Envelope published to the JetStream <c>&lt;P&gt;_FX</c> work-queue stream wrapping a <see cref="WorkItem"/>
/// with routing metadata for poison-message diagnostics and host-affinity auditing.
/// </summary>
/// <param name="Item">The transport-agnostic work item payload.</param>
/// <param name="TargetSubject">The resolved NATS subject to which the envelope was published.</param>
/// <param name="IsHostAffinity">Indicates whether the item was routed to a specific worker host.</param>
/// <param name="OriginalPreferredWorkerId">Optional originally requested worker identifier.</param>
/// <param name="EnqueuedAtUtc">UTC timestamp when the envelope was published.</param>
public sealed record NatsWorkItemEnvelope(
    WorkItem Item,
    string TargetSubject,
    bool IsHostAffinity,
    string? OriginalPreferredWorkerId,
    DateTimeOffset EnqueuedAtUtc);
