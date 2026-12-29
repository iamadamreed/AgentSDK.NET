using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Transport-agnostic unit of agent work routed across in-memory or distributed queues.
/// </summary>
public sealed record WorkItem
{
    /// <summary>Gets the unique work item identifier.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the idempotency key used for deduplication and result memoization.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Gets the root run identifier owning budgets and cancellation trees.</summary>
    public required RunId RootRunId { get; init; }

    /// <summary>Gets the scheduling priority lane.</summary>
    public WorkPriorityLane Lane { get; init; } = WorkPriorityLane.P2BatchFactory;

    /// <summary>Gets the routing mode used to select an eligible worker.</summary>
    public RoutingMode RoutingMode { get; init; } = RoutingMode.CapabilityPool;

    /// <summary>Gets the logical payload type discriminator.</summary>
    public required string PayloadType { get; init; }

    /// <summary>Gets the serialized JSON payload body.</summary>
    public required string PayloadJson { get; init; }

    /// <summary>
    /// Gets the preferred worker identifier for <see cref="RoutingMode.HostAffinity"/>
    /// and <see cref="RoutingMode.StrictHost"/> routing.
    /// </summary>
    public WorkerId? PreferredWorkerId { get; init; }

    /// <summary>Gets the optional preferred account identifier pinned to this work item.</summary>
    public AccountId? PreferredAccountId { get; init; }

    /// <summary>Gets the optional primary provider required to execute this work item.</summary>
    public AgentProviderId? RequiredProvider { get; init; }

    /// <summary>Gets ordered fallback providers permitted when the required provider is unavailable or throttled.</summary>
    public IReadOnlyList<AgentProviderId> FallbackProviders { get; init; } = [];

    /// <summary>Gets worker placement tags that must all be satisfied.</summary>
    public IReadOnlyList<string> PlacementTags { get; init; } = [];

    /// <summary>Gets toolchain version constraints that must all be satisfied.</summary>
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];

    /// <summary>Gets host capability flags (e.g. <c>bw-daemon-socket</c>) that must all be present.</summary>
    public IReadOnlyList<string> RequiredHostCapabilities { get; init; } = [];

    /// <summary>
    /// Gets the UTC expiration of a warm prompt-cache window (for example a forked subagent's
    /// 5-minute cache window). Active warm items jump ahead of non-warm items within
    /// <see cref="WorkPriorityLane.P1InFlightAndWarmForks"/>.
    /// </summary>
    public DateTimeOffset? CacheWarmUntilUtc { get; init; }

    /// <summary>Gets the maximum number of delivery attempts before dead-letter escalation.</summary>
    public int MaxDeliver { get; init; } = 3;

    /// <summary>Gets the initial lease acknowledgement timeout.</summary>
    public TimeSpan AckWait { get; init; } = TimeSpan.FromSeconds(30);
}
