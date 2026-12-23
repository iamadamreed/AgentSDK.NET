using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Deterministic, thread-safe, <see cref="TimeProvider"/>-driven in-memory implementation of <see cref="IWorkQueue"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Anti-deadlock priority scheduling:</b> lanes are ordered strictly
/// <see cref="WorkPriorityLane.P0Interactive"/> (0) &lt;
/// <see cref="WorkPriorityLane.P1InFlightAndWarmForks"/> (1) &lt;
/// <see cref="WorkPriorityLane.P2BatchFactory"/> (2). Within
/// <see cref="WorkPriorityLane.P1InFlightAndWarmForks"/>, items with an active warm prompt-cache
/// window (<see cref="WorkItem.CacheWarmUntilUtc"/> &gt; now, e.g. forked subagents within their
/// 5-minute cache TTL) preempt cold items, earliest-expiry-first, before FIFO sequence order.
/// </para>
/// <para>
/// <b>Leases and extensions:</b> leased items expire at <c>now + AckWait</c>;
/// <see cref="AckProgressAsync"/> extends the lease relative to <c>now</c> by
/// <c>extension ?? AckWait</c>. Expired leases are lazily reaped on queue operations.
/// </para>
/// <para>
/// <b>Quota backoff and DLQ:</b> <see cref="ReportAccountQuotaAsync"/> records the latest reset
/// timestamp per <c>(Provider, AccountId)</c> and steers work away (or across
/// <see cref="WorkItem.FallbackProviders"/>) until expiry. Reaching <see cref="WorkItem.MaxDeliver"/>
/// via <see cref="NackAsync"/> or lease expiry moves the item to the dead-letter list and invokes
/// the advisory callback outside the queue lock.
/// </para>
/// </remarks>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches the canonical InMemoryWorkQueue contract name.")]
public sealed class InMemoryWorkQueue : IWorkQueue
{
    private readonly TimeProvider _timeProvider;
    private readonly Action<DeadLetterAdvisory>? _onDeadLetter;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, QueueEntry> _entriesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueueEntry> _entriesByIdempotencyKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueueEntry> _activeLeases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkResult> _completedByIdempotencyKey = new(StringComparer.Ordinal);
    private readonly Dictionary<WorkerId, WorkerCapabilityAdvertisement> _workers = [];
    private readonly Dictionary<ProviderAccountKey, DateTimeOffset> _accountQuotaResetUtc = [];
    private readonly List<DeadLetterAdvisory> _deadLetters = [];
    private long _nextSequence;
    private long _nextLeaseId;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryWorkQueue"/>.
    /// </summary>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="onDeadLetter">Optional callback invoked whenever an item moves to dead-letter.</param>
    public InMemoryWorkQueue(
        TimeProvider? timeProvider = null,
        Action<DeadLetterAdvisory>? onDeadLetter = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onDeadLetter = onDeadLetter;
    }

    /// <inheritdoc />
    public Task<WorkResult?> EnqueueAsync(WorkItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ValidateWorkItem(item);

        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_completedByIdempotencyKey.TryGetValue(item.IdempotencyKey, out WorkResult? memoized))
            {
                return Task.FromResult<WorkResult?>(memoized);
            }

            if (_entriesByIdempotencyKey.ContainsKey(item.IdempotencyKey)
                || _entriesById.ContainsKey(item.Id))
            {
                return Task.FromResult<WorkResult?>(null);
            }

            QueueEntry entry = new(item, ++_nextSequence);
            _entriesById[item.Id] = entry;
            _entriesByIdempotencyKey[item.IdempotencyKey] = entry;
            return Task.FromResult<WorkResult?>(null);
        }
    }

    /// <inheritdoc />
    public Task RegisterWorkerAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _workers[worker.WorkerId] = worker;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<WorkLease?> TryDequeueAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        WorkLease? selectedLease = null;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now);
            PruneExpiredQuotasLocked(now);
            _workers[worker.WorkerId] = worker;

            if (worker.HeartbeatExpiresAtUtc <= now || worker.ActiveSlots >= worker.MaxConcurrency)
            {
                selectedLease = null;
            }
            else
            {
                selectedLease = SelectNextLeaseLocked(worker, now);
            }
        }

        InvokeDeadLetterCallbacks(advisories);
        return Task.FromResult(selectedLease);
    }

    /// <inheritdoc />
    public Task<bool> AckAsync(string leaseId, WorkResult result, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        ArgumentNullException.ThrowIfNull(result);
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        bool acknowledged = false;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now);
            if (_activeLeases.Remove(leaseId, out QueueEntry? entry))
            {
                RemoveEntryLocked(entry);
                WorkResult stored = result.CompletedAtUtc == default
                    ? result with { CompletedAtUtc = now }
                    : result;
                _completedByIdempotencyKey.TryAdd(entry.Item.IdempotencyKey, stored);
                acknowledged = true;
            }
        }

        InvokeDeadLetterCallbacks(advisories);
        return Task.FromResult(acknowledged);
    }

    /// <inheritdoc />
    public Task<bool> AckProgressAsync(
        string leaseId,
        TimeSpan? extension = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        if (extension is { } extValue && extValue <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(extension), extValue, "Extension must be positive.");
        }

        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        bool extended = false;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now);
            if (_activeLeases.TryGetValue(leaseId, out QueueEntry? entry) && entry.ActiveLease is { } lease)
            {
                TimeSpan extendBy = extension ?? lease.Item.AckWait;
                entry.ActiveLease = lease with { ExpiresAtUtc = now + extendBy };
                extended = true;
            }
        }

        InvokeDeadLetterCallbacks(advisories);
        return Task.FromResult(extended);
    }

    /// <inheritdoc />
    public Task<bool> NackAsync(string leaseId, string? reason = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        bool processed = false;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now);
            if (_activeLeases.Remove(leaseId, out QueueEntry? entry))
            {
                WorkerId? lastWorker = entry.ActiveLease?.WorkerId;
                entry.ActiveLease = null;

                if (entry.DeliveryCount >= entry.Item.MaxDeliver)
                {
                    DeadLetterAdvisory advisory = MoveToDeadLetterLocked(
                        entry,
                        string.IsNullOrWhiteSpace(reason) ? "Maximum delivery attempts exhausted." : reason,
                        now,
                        lastWorker);
                    advisories ??= [];
                    advisories.Add(advisory);
                }

                processed = true;
            }
        }

        InvokeDeadLetterCallbacks(advisories);
        return Task.FromResult(processed);
    }

    /// <inheritdoc />
    public Task ReportAccountQuotaAsync(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset resetsAtUtc,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        ProviderAccountKey key = new(provider, accountId);

        lock (_gate)
        {
            if (resetsAtUtc <= now)
            {
                _accountQuotaResetUtc.Remove(key);
            }
            // Monotonic max: never let a shorter quota report overwrite a later known reset time.
            else if (!_accountQuotaResetUtc.TryGetValue(key, out DateTimeOffset existing) || resetsAtUtc > existing)
            {
                _accountQuotaResetUtc[key] = resetsAtUtc;
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<WorkResult?> TryGetMemoizedResultAsync(string idempotencyKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(
                _completedByIdempotencyKey.TryGetValue(idempotencyKey, out WorkResult? result)
                    ? result
                    : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DeadLetterAdvisory>> GetDeadLettersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        IReadOnlyList<DeadLetterAdvisory> snapshot;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now);
            snapshot = [.. _deadLetters];
        }

        // Invoke callbacks outside _gate to avoid re-entrancy deadlocks if handlers call back into the queue.
        InvokeDeadLetterCallbacks(advisories);
        return Task.FromResult(snapshot);
    }

    private WorkLease? SelectNextLeaseLocked(WorkerCapabilityAdvertisement worker, DateTimeOffset now)
    {
        QueueEntry? bestEntry = null;
        AgentProviderId? bestProvider = null;
        bool bestWasFailover = false;

        List<QueueEntry>? alreadyCompleted = null;

        foreach (QueueEntry entry in _entriesById.Values)
        {
            if (entry.ActiveLease is not null)
            {
                continue;
            }

            if (_completedByIdempotencyKey.ContainsKey(entry.Item.IdempotencyKey))
            {
                alreadyCompleted ??= [];
                alreadyCompleted.Add(entry);
                continue;
            }

            if (!TryMatchWorkerLocked(entry.Item, worker, now, out AgentProviderId? assignedProvider, out bool wasFailover))
            {
                continue;
            }

            if (bestEntry is null || ComparePriority(entry, bestEntry, now) < 0)
            {
                bestEntry = entry;
                bestProvider = assignedProvider;
                bestWasFailover = wasFailover;
            }
        }

        if (alreadyCompleted is not null)
        {
            foreach (QueueEntry completed in alreadyCompleted)
            {
                RemoveEntryLocked(completed);
            }
        }

        if (bestEntry is null)
        {
            return null;
        }

        return IssueLeaseLocked(bestEntry, worker.WorkerId, bestProvider, bestWasFailover, now);
    }

    private WorkLease IssueLeaseLocked(
        QueueEntry entry,
        WorkerId workerId,
        AgentProviderId? assignedProvider,
        bool wasAffinityFailover,
        DateTimeOffset now)
    {
        entry.DeliveryCount++;
        string leaseId = string.Create(CultureInfo.InvariantCulture, $"lease-{++_nextLeaseId}");
        WorkLease lease = new(
            LeaseId: leaseId,
            Item: entry.Item,
            WorkerId: workerId,
            AssignedProvider: assignedProvider,
            AssignedAccountId: entry.Item.PreferredAccountId,
            DeliveryAttempt: entry.DeliveryCount,
            LeasedAtUtc: now,
            ExpiresAtUtc: now + entry.Item.AckWait,
            WasAffinityFailover: wasAffinityFailover);

        entry.ActiveLease = lease;
        _activeLeases[leaseId] = entry;
        return lease;
    }

    private static void ValidateWorkItem(WorkItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
        {
            throw new ArgumentException("Work item Id must not be empty.", nameof(item));
        }

        if (string.IsNullOrWhiteSpace(item.IdempotencyKey))
        {
            throw new ArgumentException("Work item IdempotencyKey must not be empty.", nameof(item));
        }

        if (string.IsNullOrWhiteSpace(item.PayloadType))
        {
            throw new ArgumentException("Work item PayloadType must not be empty.", nameof(item));
        }

        if (item.PayloadJson is null)
        {
            throw new ArgumentException("Work item PayloadJson must not be null.", nameof(item));
        }

        if (item.MaxDeliver < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(item), item.MaxDeliver, "MaxDeliver must be at least 1.");
        }

        if (item.AckWait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(item), item.AckWait, "AckWait must be positive.");
        }
    }

    private bool TryMatchWorkerLocked(
        WorkItem item,
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        out AgentProviderId? assignedProvider,
        out bool wasAffinityFailover)
    {
        assignedProvider = null;
        wasAffinityFailover = false;

        if (item.RoutingMode == RoutingMode.HostAffinity && item.PreferredWorkerId is { } preferredWorkerId)
        {
            if (preferredWorkerId != worker.WorkerId)
            {
                bool preferredExpired = _workers.TryGetValue(preferredWorkerId, out WorkerCapabilityAdvertisement? preferred)
                    && preferred.HeartbeatExpiresAtUtc <= now;
                if (!preferredExpired)
                {
                    return false;
                }

                wasAffinityFailover = true;
            }
        }

        if (!ContainsAllOrdinal(worker.PlacementTags, item.PlacementTags))
        {
            return false;
        }

        if (!ContainsAllOrdinal(worker.HostCapabilities, item.RequiredHostCapabilities))
        {
            return false;
        }

        if (item.RequiredToolchains.Count > 0
            && !WorkerToolchainProbe.SatisfiesAll(worker.InstalledToolchains, item.RequiredToolchains))
        {
            return false;
        }

        return TryMatchProviderLocked(item, worker, now, out assignedProvider);
    }

    private bool TryMatchProviderLocked(
        WorkItem item,
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        out AgentProviderId? assignedProvider)
    {
        assignedProvider = null;

        AccountId? pinnedAccount = item.PreferredAccountId;
        if (pinnedAccount is { } account && worker.ThrottledAccounts.Contains(account))
        {
            return false;
        }

        bool hasExplicitProviderConstraint = item.RequiredProvider is not null || item.FallbackProviders.Count > 0;
        if (hasExplicitProviderConstraint)
        {
            if (item.RequiredProvider is { } required
                && worker.SupportedProviders.Contains(required)
                && !IsAccountThrottledLocked(required, pinnedAccount, now))
            {
                assignedProvider = required;
                return true;
            }

            foreach (AgentProviderId fallback in item.FallbackProviders)
            {
                if (worker.SupportedProviders.Contains(fallback)
                    && !IsAccountThrottledLocked(fallback, pinnedAccount, now))
                {
                    assignedProvider = fallback;
                    return true;
                }
            }

            return false;
        }

        if (worker.SupportedProviders.Count == 0)
        {
            return pinnedAccount is null || !IsAccountThrottledForAnyProviderLocked(pinnedAccount.Value, now);
        }

        foreach (AgentProviderId supported in worker.SupportedProviders)
        {
            if (!IsAccountThrottledLocked(supported, pinnedAccount, now))
            {
                assignedProvider = supported;
                return true;
            }
        }

        return false;
    }

    private bool IsAccountThrottledLocked(AgentProviderId provider, AccountId? accountId, DateTimeOffset now)
    {
        if (accountId is not { } acct)
        {
            return false;
        }

        return _accountQuotaResetUtc.TryGetValue(new ProviderAccountKey(provider, acct), out DateTimeOffset resetUtc)
            && resetUtc > now;
    }

    private bool IsAccountThrottledForAnyProviderLocked(AccountId accountId, DateTimeOffset now)
    {
        foreach ((ProviderAccountKey key, DateTimeOffset resetUtc) in _accountQuotaResetUtc)
        {
            if (key.AccountId == accountId && resetUtc > now)
            {
                return true;
            }
        }

        return false;
    }

    private void PruneExpiredQuotasLocked(DateTimeOffset now)
    {
        List<ProviderAccountKey>? expired = null;
        foreach ((ProviderAccountKey key, DateTimeOffset resetUtc) in _accountQuotaResetUtc)
        {
            if (resetUtc <= now)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (ProviderAccountKey key in expired)
            {
                _accountQuotaResetUtc.Remove(key);
            }
        }
    }

    private List<DeadLetterAdvisory>? ReapExpiredLeasesLocked(DateTimeOffset now)
    {
        List<string>? expiredLeaseIds = null;
        foreach ((string leaseId, QueueEntry entry) in _activeLeases)
        {
            if (entry.ActiveLease is { } lease && lease.ExpiresAtUtc <= now)
            {
                expiredLeaseIds ??= [];
                expiredLeaseIds.Add(leaseId);
            }
        }

        if (expiredLeaseIds is null)
        {
            return null;
        }

        List<DeadLetterAdvisory>? advisories = null;
        foreach (string leaseId in expiredLeaseIds)
        {
            if (!_activeLeases.Remove(leaseId, out QueueEntry? entry))
            {
                continue;
            }

            WorkerId? lastWorker = entry.ActiveLease?.WorkerId;
            entry.ActiveLease = null;

            if (entry.DeliveryCount >= entry.Item.MaxDeliver)
            {
                advisories ??= [];
                advisories.Add(MoveToDeadLetterLocked(
                    entry,
                    "Lease expired and maximum delivery attempts exhausted.",
                    now,
                    lastWorker));
            }
        }

        return advisories;
    }

    private DeadLetterAdvisory MoveToDeadLetterLocked(
        QueueEntry entry,
        string reason,
        DateTimeOffset now,
        WorkerId? lastWorkerId)
    {
        RemoveEntryLocked(entry);
        DeadLetterAdvisory advisory = new(
            Item: entry.Item,
            DeliveryAttempts: entry.DeliveryCount,
            Reason: reason,
            DeadLetteredAtUtc: now,
            LastWorkerId: lastWorkerId);
        _deadLetters.Add(advisory);
        return advisory;
    }

    private void RemoveEntryLocked(QueueEntry entry)
    {
        _entriesById.Remove(entry.Item.Id);
        _entriesByIdempotencyKey.Remove(entry.Item.IdempotencyKey);
    }

    private void InvokeDeadLetterCallbacks(List<DeadLetterAdvisory>? advisories)
    {
        if (advisories is null || _onDeadLetter is null)
        {
            return;
        }

        foreach (DeadLetterAdvisory advisory in advisories)
        {
            _onDeadLetter(advisory);
        }
    }

    private static int ComparePriority(QueueEntry left, QueueEntry right, DateTimeOffset now)
    {
        int laneCmp = ((int)left.Item.Lane).CompareTo((int)right.Item.Lane);
        if (laneCmp != 0)
        {
            return laneCmp;
        }

        // Warm P1 forks (e.g. <5m prompt-cache window) jump ahead of cold P1 items, earliest expiry first.
        if (left.Item.Lane == WorkPriorityLane.P1InFlightAndWarmForks)
        {
            bool leftWarm = left.Item.CacheWarmUntilUtc is { } lw && lw > now;
            bool rightWarm = right.Item.CacheWarmUntilUtc is { } rw && rw > now;
            if (leftWarm != rightWarm)
            {
                return leftWarm ? -1 : 1;
            }

            if (leftWarm)
            {
                int expiryCmp = left.Item.CacheWarmUntilUtc!.Value.CompareTo(right.Item.CacheWarmUntilUtc!.Value);
                if (expiryCmp != 0)
                {
                    return expiryCmp;
                }
            }
        }

        return left.Sequence.CompareTo(right.Sequence);
    }

    private static bool ContainsAllOrdinal(IReadOnlyList<string> available, IReadOnlyList<string> required)
    {
        for (int i = 0; i < required.Count; i++)
        {
            string target = required[i];
            bool found = false;
            for (int j = 0; j < available.Count; j++)
            {
                if (string.Equals(available[j], target, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class QueueEntry(WorkItem item, long sequence)
    {
        public WorkItem Item { get; } = item;

        public long Sequence { get; } = sequence;

        public int DeliveryCount { get; set; }

        public WorkLease? ActiveLease { get; set; }
    }

    private readonly record struct ProviderAccountKey(AgentProviderId Provider, AccountId AccountId);
}
