using System.Diagnostics.CodeAnalysis;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Transport-agnostic work queue supporting priority lanes, warm-cache fork priority,
/// host-affinity failover, capability-pool routing, leases, idempotency memoization,
/// quota backoff, and dead-letter advisories.
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches the canonical IWorkQueue contract name.")]
public interface IWorkQueue
{
    /// <summary>
    /// Enqueues a work item, or returns a memoized <see cref="WorkResult"/> if its
    /// <see cref="WorkItem.IdempotencyKey"/> has already completed.
    /// </summary>
    /// <param name="item">The work item to enqueue.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The memoized result when already completed; otherwise <see langword="null"/>.</returns>
    Task<WorkResult?> EnqueueAsync(WorkItem item, CancellationToken ct = default);

    /// <summary>
    /// Registers or refreshes a worker capability advertisement and heartbeat deadline.
    /// </summary>
    /// <param name="worker">The worker advertisement.</param>
    /// <param name="ct">Cancellation token.</param>
    Task RegisterWorkerAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default);

    /// <summary>
    /// Attempts to lease the highest-priority eligible work item for <paramref name="worker"/>.
    /// </summary>
    /// <param name="worker">The polling worker's current capability advertisement.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An active lease if matching work is available; otherwise <see langword="null"/>.</returns>
    Task<WorkLease?> TryDequeueAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default);

    /// <summary>
    /// Acknowledges successful or terminal completion of a lease and memoizes <paramref name="result"/>.
    /// </summary>
    /// <param name="leaseId">The active lease identifier.</param>
    /// <param name="result">The terminal work result.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the lease was active and acknowledged; otherwise <see langword="false"/>.</returns>
    Task<bool> AckAsync(string leaseId, WorkResult result, CancellationToken ct = default);

    /// <summary>
    /// Extends an active lease's expiry while work is still executing.
    /// </summary>
    /// <param name="leaseId">The active lease identifier.</param>
    /// <param name="extension">Optional extension duration from now; defaults to the item's <see cref="WorkItem.AckWait"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the lease was active and extended; otherwise <see langword="false"/>.</returns>
    Task<bool> AckProgressAsync(string leaseId, TimeSpan? extension = null, CancellationToken ct = default);

    /// <summary>
    /// Negatively acknowledges an active lease, scheduling redelivery or escalating to dead-letter
    /// when <see cref="WorkItem.MaxDeliver"/> has been reached.
    /// </summary>
    /// <param name="leaseId">The active lease identifier.</param>
    /// <param name="reason">Optional failure or nack reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the lease was active and processed; otherwise <see langword="false"/>.</returns>
    Task<bool> NackAsync(string leaseId, string? reason = null, CancellationToken ct = default);

    /// <summary>
    /// Records that a provider account is quota-exhausted and pauses pulls pinned to it until
    /// <paramref name="resetsAtUtc"/>.
    /// </summary>
    /// <param name="provider">The affected provider.</param>
    /// <param name="accountId">The exhausted account identifier.</param>
    /// <param name="resetsAtUtc">UTC timestamp when quota resets.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ReportAccountQuotaAsync(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset resetsAtUtc,
        CancellationToken ct = default);

    /// <summary>
    /// Looks up a previously memoized <see cref="WorkResult"/> by idempotency key.
    /// </summary>
    /// <param name="idempotencyKey">The idempotency key to query.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The memoized result if completed; otherwise <see langword="null"/>.</returns>
    Task<WorkResult?> TryGetMemoizedResultAsync(string idempotencyKey, CancellationToken ct = default);

    /// <summary>
    /// Returns a snapshot of all recorded dead-letter advisories.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Recorded dead-letter advisories in chronological order.</returns>
    Task<IReadOnlyList<DeadLetterAdvisory>> GetDeadLettersAsync(CancellationToken ct = default);
}
