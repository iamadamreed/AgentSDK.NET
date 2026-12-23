using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Active time-bounded delivery lease granting a worker exclusive ownership of a <see cref="WorkItem"/>.
/// </summary>
/// <param name="LeaseId">Unique identifier for this delivery lease.</param>
/// <param name="Item">The leased work item.</param>
/// <param name="WorkerId">The worker holding the lease.</param>
/// <param name="AssignedProvider">The matched provider selected for execution, if any.</param>
/// <param name="AssignedAccountId">The account identifier assigned to this lease, if pinned.</param>
/// <param name="DeliveryAttempt">1-based delivery attempt number.</param>
/// <param name="LeasedAtUtc">UTC timestamp when the lease was issued.</param>
/// <param name="ExpiresAtUtc">UTC timestamp when the lease expires unless extended or acknowledged.</param>
/// <param name="WasAffinityFailover">Whether this lease resulted from failing over an expired host-affinity worker.</param>
public sealed record WorkLease(
    string LeaseId,
    WorkItem Item,
    WorkerId WorkerId,
    AgentProviderId? AssignedProvider,
    AccountId? AssignedAccountId,
    int DeliveryAttempt,
    DateTimeOffset LeasedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool WasAffinityFailover = false);
