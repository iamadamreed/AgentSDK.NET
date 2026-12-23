using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Poison-message advisory emitted when a <see cref="WorkItem"/> exhausts <see cref="WorkItem.MaxDeliver"/>.
/// </summary>
/// <param name="Item">The dead-lettered work item.</param>
/// <param name="DeliveryAttempts">Total delivery attempts performed.</param>
/// <param name="Reason">Reason the item was moved to dead-letter.</param>
/// <param name="DeadLetteredAtUtc">UTC timestamp when the advisory was recorded.</param>
/// <param name="LastWorkerId">Optional identifier of the last worker holding a lease.</param>
public sealed record DeadLetterAdvisory(
    WorkItem Item,
    int DeliveryAttempts,
    string Reason,
    DateTimeOffset DeadLetteredAtUtc,
    WorkerId? LastWorkerId = null);
