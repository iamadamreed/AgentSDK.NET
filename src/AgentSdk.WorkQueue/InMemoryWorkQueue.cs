using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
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
public sealed class InMemoryWorkQueue : IWorkQueue, IDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly Action<DeadLetterAdvisory>? _onDeadLetter;
    private readonly InMemoryWorkQueueOptions _options;
    private readonly ITimer? _reaperTimer;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, QueueEntry> _entriesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueueEntry> _entriesByIdempotencyKey = new(StringComparer.Ordinal);
    private readonly LinkedList<QueueEntry>[] _entriesByLane = [[], [], []];
    private readonly Dictionary<string, QueueEntry> _activeLeases = new(StringComparer.Ordinal);
    private readonly PriorityQueue<LeaseExpiration, DateTimeOffset> _leaseExpirations = new();
    private readonly HashSet<string> _leasesWithAdmissionSlot = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompletedEntry> _completedByIdempotencyKey = new(StringComparer.Ordinal);
    private readonly Queue<CompletedExpiration> _completedExpirations = new();
    private readonly Dictionary<WorkerId, WorkerCapabilityAdvertisement> _workers = [];
    private readonly Dictionary<AgentProviderId, string> _providerCircuitKeys = [];
    private readonly Dictionary<ProviderAccountKey, DateTimeOffset> _accountQuotaResetUtc = [];
    private readonly Queue<DeadLetterAdvisory> _deadLetters = new();
    private long _nextSequence;
    private long _nextLeaseId;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryWorkQueue"/>.
    /// </summary>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="onDeadLetter">Optional callback invoked whenever an item moves to dead-letter.</param>
    /// <param name="options">Optional queue bounds, retry backoff, and resilience gates.</param>
    public InMemoryWorkQueue(
        TimeProvider? timeProvider = null,
        Action<DeadLetterAdvisory>? onDeadLetter = null,
        InMemoryWorkQueueOptions? options = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onDeadLetter = onDeadLetter;
        _options = options ?? new InMemoryWorkQueueOptions();

        if (_options.ReaperInterval > TimeSpan.Zero && _options.ReaperInterval != Timeout.InfiniteTimeSpan)
        {
            _reaperTimer = BackgroundTaskRunner.CreateDetachedTimer(
                _timeProvider,
                static state => ((InMemoryWorkQueue)state!).OnReaperTimerTick(),
                state: this,
                _options.ReaperInterval,
                _options.ReaperInterval);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _reaperTimer?.Dispose();

        int slotsToRelease;
        lock (_gate)
        {
            slotsToRelease = _leasesWithAdmissionSlot.Count;
            _leasesWithAdmissionSlot.Clear();
        }

        ReleaseAdmissionSlots(slotsToRelease);
    }

    /// <inheritdoc />
    public Task<WorkResult?> EnqueueAsync(WorkItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ValidateWorkItem(item);

        ct.ThrowIfCancellationRequested();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            PruneExpiredCompletedLocked(now);

            if (_completedByIdempotencyKey.TryGetValue(item.IdempotencyKey, out CompletedEntry? memoized))
            {
                return Task.FromResult<WorkResult?>(memoized.Result);
            }

            if (_entriesByIdempotencyKey.ContainsKey(item.IdempotencyKey)
                || _entriesById.ContainsKey(item.Id))
            {
                return Task.FromResult<WorkResult?>(null);
            }

            if (_options.MaxQueueDepth > 0 && _entriesById.Count >= _options.MaxQueueDepth)
            {
                throw new InvalidOperationException($"Work queue depth limit ({_options.MaxQueueDepth}) reached.");
            }

            QueueEntry entry = new(item, ++_nextSequence);
            _entriesById[item.Id] = entry;
            _entriesByIdempotencyKey[item.IdempotencyKey] = entry;
            entry.LaneNode = GetLaneList(item.Lane).AddLast(entry);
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
    public async Task<WorkLease?> TryDequeueAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ct.ThrowIfCancellationRequested();

        bool acquiredAdmissionSlot = false;
        if (_options.AdmissionController is { } admission)
        {
            AdmissionDecision decision = await admission
                .TryAdmitProcessAsync(Environment.CurrentDirectory, tempDirectory: null, ct)
                .ConfigureAwait(false);
            if (!decision.Admitted)
            {
                return null;
            }

            acquiredAdmissionSlot = true;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        int releasedSlots;
        WorkLease? selectedLease;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now, out releasedSlots);
            PruneExpiredQuotasLocked(now);
            PruneExpiredCompletedLocked(now);
            _workers[worker.WorkerId] = worker;

            if (worker.HeartbeatExpiresAtUtc <= now || worker.ActiveSlots >= worker.MaxConcurrency)
            {
                selectedLease = null;
            }
            else
            {
                selectedLease = SelectNextLeaseLocked(worker, now);
                if (selectedLease is not null && acquiredAdmissionSlot)
                {
                    _leasesWithAdmissionSlot.Add(selectedLease.LeaseId);
                    acquiredAdmissionSlot = false;
                }
            }
        }

        if (acquiredAdmissionSlot)
        {
            releasedSlots++;
        }

        ReleaseAdmissionSlots(releasedSlots);
        InvokeDeadLetterCallbacks(advisories);
        return selectedLease;
    }

    /// <inheritdoc />
    public Task<bool> AckAsync(string leaseId, WorkResult result, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        ArgumentNullException.ThrowIfNull(result);
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        int releasedSlots;
        bool acknowledged = false;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now, out releasedSlots);
            PruneExpiredCompletedLocked(now);
            if (_activeLeases.Remove(leaseId, out QueueEntry? entry))
            {
                if (_leasesWithAdmissionSlot.Remove(leaseId))
                {
                    releasedSlots++;
                }

                RemoveEntryLocked(entry);
                WorkResult stored = result.CompletedAtUtc == default
                    ? result with { CompletedAtUtc = now }
                    : result;
                RecordCompletedLocked(entry.Item.IdempotencyKey, stored, now);
                acknowledged = true;
            }
        }

        ReleaseAdmissionSlots(releasedSlots);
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
        int releasedSlots;
        bool extended = false;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now, out releasedSlots);
            if (_activeLeases.TryGetValue(leaseId, out QueueEntry? entry) && entry.ActiveLease is { } lease)
            {
                extended = TryExtendLeaseLocked(entry, lease, extension, now);
            }
        }

        ReleaseAdmissionSlots(releasedSlots);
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
        int releasedSlots;
        bool processed = false;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now, out releasedSlots);
            if (_activeLeases.Remove(leaseId, out QueueEntry? entry))
            {
                if (_leasesWithAdmissionSlot.Remove(leaseId))
                {
                    releasedSlots++;
                }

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
                else
                {
                    entry.NotBeforeUtc = now + ComputeRedeliveryBackoff(entry.DeliveryCount);
                }

                processed = true;
            }
        }

        ReleaseAdmissionSlots(releasedSlots);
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

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            PruneExpiredCompletedLocked(now);
            return Task.FromResult(
                _completedByIdempotencyKey.TryGetValue(idempotencyKey, out CompletedEntry? entry)
                    ? entry.Result
                    : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DeadLetterAdvisory>> GetDeadLettersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        int releasedSlots;
        IReadOnlyList<DeadLetterAdvisory> snapshot;

        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now, out releasedSlots);
            snapshot = [.. _deadLetters];
        }

        // Invoke callbacks outside _gate to avoid re-entrancy deadlocks if handlers call back into the queue.
        ReleaseAdmissionSlots(releasedSlots);
        InvokeDeadLetterCallbacks(advisories);
        return Task.FromResult(snapshot);
    }

    private WorkLease? SelectNextLeaseLocked(WorkerCapabilityAdvertisement worker, DateTimeOffset now)
    {
        List<QueueEntry>? alreadyCompleted = null;
        QueueEntry? bestEntry = null;
        AgentProviderId? bestProvider = null;
        bool bestWasFailover = false;

        for (int laneIndex = 0; laneIndex < _entriesByLane.Length; laneIndex++)
        {
            LinkedList<QueueEntry> laneEntries = _entriesByLane[laneIndex];
            if (laneEntries.Count == 0)
            {
                continue;
            }

            bool isP1 = laneIndex == (int)WorkPriorityLane.P1InFlightAndWarmForks;
            if (TrySelectFromLaneLocked(
                laneEntries,
                isP1,
                worker,
                now,
                ref alreadyCompleted,
                out bestEntry,
                out bestProvider,
                out bestWasFailover))
            {
                break;
            }
        }

        if (alreadyCompleted is not null)
        {
            foreach (QueueEntry completed in alreadyCompleted)
            {
                RemoveEntryLocked(completed);
            }
        }

        return bestEntry is null
            ? null
            : IssueLeaseLocked(bestEntry, worker.WorkerId, bestProvider, bestWasFailover, now);
    }

    private bool TrySelectFromLaneLocked(
        LinkedList<QueueEntry> laneEntries,
        bool isP1,
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        ref List<QueueEntry>? alreadyCompleted,
        out QueueEntry? bestEntry,
        out AgentProviderId? bestProvider,
        out bool bestWasFailover)
    {
        bestEntry = null;
        bestProvider = null;
        bestWasFailover = false;

        foreach (QueueEntry entry in laneEntries)
        {
            if (entry.ActiveLease is not null || (entry.NotBeforeUtc is { } notBefore && notBefore > now))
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

            if (!isP1)
            {
                // Lanes are append-ordered by strictly increasing Sequence; first match wins.
                bestEntry = entry;
                bestProvider = assignedProvider;
                bestWasFailover = wasFailover;
                return true;
            }

            if (bestEntry is null || ComparePriority(entry, bestEntry, now) < 0)
            {
                bestEntry = entry;
                bestProvider = assignedProvider;
                bestWasFailover = wasFailover;
            }
        }

        return bestEntry is not null;
    }

    private WorkLease IssueLeaseLocked(
        QueueEntry entry,
        WorkerId workerId,
        AgentProviderId? assignedProvider,
        bool wasAffinityFailover,
        DateTimeOffset now)
    {
        entry.DeliveryCount++;
        entry.NotBeforeUtc = null;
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
        _leaseExpirations.Enqueue(new LeaseExpiration(leaseId, lease.ExpiresAtUtc), lease.ExpiresAtUtc);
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

        if (item.RoutingMode == RoutingMode.StrictHost
            && (item.PreferredWorkerId is not { } strictWorker || string.IsNullOrWhiteSpace(strictWorker.Value)))
        {
            throw new ArgumentException("Work item PreferredWorkerId is required when RoutingMode is StrictHost.", nameof(item));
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

        if (item.RoutingMode == RoutingMode.StrictHost)
        {
            if (item.PreferredWorkerId is not { } strictWorkerId || strictWorkerId != worker.WorkerId)
            {
                return false;
            }
        }
        else if (item.RoutingMode == RoutingMode.HostAffinity && item.PreferredWorkerId is { } preferredWorkerId)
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
                && !IsAccountThrottledLocked(required, pinnedAccount, now)
                && !IsProviderCircuitOpen(required))
            {
                assignedProvider = required;
                return true;
            }

            foreach (AgentProviderId fallback in item.FallbackProviders)
            {
                if (worker.SupportedProviders.Contains(fallback)
                    && !IsAccountThrottledLocked(fallback, pinnedAccount, now)
                    && !IsProviderCircuitOpen(fallback))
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
            if (!IsAccountThrottledLocked(supported, pinnedAccount, now)
                && !IsProviderCircuitOpen(supported))
            {
                assignedProvider = supported;
                return true;
            }
        }

        return false;
    }

    private bool IsProviderCircuitOpen(AgentProviderId provider)
    {
        if (_options.CrashLoopBreaker is not { } breaker)
        {
            return false;
        }

        if (!_providerCircuitKeys.TryGetValue(provider, out string? key))
        {
            key = string.Concat("provider:", provider.Value);
            _providerCircuitKeys[provider] = key;
        }

        return breaker.GetState(key) == CircuitState.Open;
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

    private List<DeadLetterAdvisory>? ReapExpiredLeasesLocked(DateTimeOffset now, out int releasedSlots)
    {
        releasedSlots = 0;
        List<DeadLetterAdvisory>? advisories = null;

        while (_leaseExpirations.TryPeek(out LeaseExpiration head, out DateTimeOffset priority) && priority <= now)
        {
            _leaseExpirations.Dequeue();
            if (!_activeLeases.TryGetValue(head.LeaseId, out QueueEntry? entry)
                || entry.ActiveLease is not { } expiredLease
                || expiredLease.ExpiresAtUtc != head.ExpiresAtUtc)
            {
                // Stale heap entry from an already acked/nacked/reaped or extended lease.
                continue;
            }

            _activeLeases.Remove(head.LeaseId);
            if (_leasesWithAdmissionSlot.Remove(head.LeaseId))
            {
                releasedSlots++;
            }

            WorkerId? lastWorker = expiredLease.WorkerId;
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
            else
            {
                entry.NotBeforeUtc = expiredLease.ExpiresAtUtc + ComputeRedeliveryBackoff(entry.DeliveryCount);
            }
        }

        return advisories;
    }

    private bool TryExtendLeaseLocked(QueueEntry entry, WorkLease lease, TimeSpan? extension, DateTimeOffset now)
    {
        TimeSpan extendBy = extension ?? lease.Item.AckWait;
        DateTimeOffset candidateExpiry = now + extendBy;
        if (_options.MaxLeaseDuration > TimeSpan.Zero && _options.MaxLeaseDuration != Timeout.InfiniteTimeSpan)
        {
            DateTimeOffset maxExpiry = lease.LeasedAtUtc + _options.MaxLeaseDuration;
            if (maxExpiry <= now)
            {
                return false;
            }

            if (candidateExpiry > maxExpiry)
            {
                candidateExpiry = maxExpiry;
            }
        }

        entry.ActiveLease = lease with { ExpiresAtUtc = candidateExpiry };
        _leaseExpirations.Enqueue(new LeaseExpiration(lease.LeaseId, candidateExpiry), candidateExpiry);
        return true;
    }

    private void RecordCompletedLocked(string idempotencyKey, WorkResult result, DateTimeOffset now)
    {
        if (_options.CompletedIdempotencyTtl == TimeSpan.Zero)
        {
            return;
        }

        DateTimeOffset? expiresAt = _options.CompletedIdempotencyTtl > TimeSpan.Zero
            && _options.CompletedIdempotencyTtl != Timeout.InfiniteTimeSpan
                ? now + _options.CompletedIdempotencyTtl
                : null;
        if (_completedByIdempotencyKey.TryAdd(idempotencyKey, new CompletedEntry(result, expiresAt))
            && expiresAt is { } expiry)
        {
            _completedExpirations.Enqueue(new CompletedExpiration(idempotencyKey, expiry));
        }
    }

    private void PruneExpiredCompletedLocked(DateTimeOffset now)
    {
        while (_completedExpirations.TryPeek(out CompletedExpiration head) && head.ExpiresAtUtc <= now)
        {
            _completedExpirations.Dequeue();
            if (_completedByIdempotencyKey.TryGetValue(head.IdempotencyKey, out CompletedEntry? entry)
                && entry.ExpiresAtUtc is { } expiry
                && expiry <= now)
            {
                _completedByIdempotencyKey.Remove(head.IdempotencyKey);
            }
        }
    }

    private TimeSpan ComputeRedeliveryBackoff(int deliveryCount)
    {
        if (_options.BaseRedeliveryBackoff <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        int exponent = Math.Max(0, deliveryCount - 1);
        double factor = Math.Pow(2, Math.Min(exponent, 20));
        double ticks = _options.BaseRedeliveryBackoff.Ticks * factor;
        double maxTicks = _options.MaxRedeliveryBackoff > TimeSpan.Zero
            ? _options.MaxRedeliveryBackoff.Ticks
            : double.MaxValue;
        long clampedTicks = ticks >= maxTicks || ticks >= TimeSpan.MaxValue.Ticks
            ? (long)Math.Min(maxTicks, TimeSpan.MaxValue.Ticks)
            : (long)ticks;
        return TimeSpan.FromTicks(clampedTicks);
    }

    private void OnReaperTimerTick()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<DeadLetterAdvisory>? advisories;
        int releasedSlots;
        lock (_gate)
        {
            advisories = ReapExpiredLeasesLocked(now, out releasedSlots);
            PruneExpiredQuotasLocked(now);
            PruneExpiredCompletedLocked(now);
        }

        ReleaseAdmissionSlots(releasedSlots);
        InvokeDeadLetterCallbacks(advisories);
    }

    private void ReleaseAdmissionSlots(int count)
    {
        if (count <= 0 || _options.AdmissionController is not { } admission)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            admission.ReleaseProcessSlot();
        }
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
        _deadLetters.Enqueue(advisory);
        while (_options.MaxDeadLetters >= 0 && _deadLetters.Count > _options.MaxDeadLetters)
        {
            _deadLetters.Dequeue();
        }

        return advisory;
    }

    private void RemoveEntryLocked(QueueEntry entry)
    {
        _entriesById.Remove(entry.Item.Id);
        _entriesByIdempotencyKey.Remove(entry.Item.IdempotencyKey);
        if (entry.LaneNode is { } node)
        {
            node.List?.Remove(node);
            entry.LaneNode = null;
        }
    }

    private LinkedList<QueueEntry> GetLaneList(WorkPriorityLane lane)
    {
        int index = (int)lane;
        return index >= 0 && index < _entriesByLane.Length
            ? _entriesByLane[index]
            : _entriesByLane[^1];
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

        public DateTimeOffset? NotBeforeUtc { get; set; }

        public LinkedListNode<QueueEntry>? LaneNode { get; set; }
    }

    private sealed record CompletedEntry(WorkResult Result, DateTimeOffset? ExpiresAtUtc);

    private readonly record struct CompletedExpiration(string IdempotencyKey, DateTimeOffset ExpiresAtUtc);

    private readonly record struct LeaseExpiration(string LeaseId, DateTimeOffset ExpiresAtUtc);

    private readonly struct ProviderAccountKey(AgentProviderId provider, AccountId accountId) : IEquatable<ProviderAccountKey>
    {
        public AgentProviderId Provider { get; } = provider;

        public AccountId AccountId { get; } = accountId;

        public bool Equals(ProviderAccountKey other) =>
            Provider == other.Provider && AccountId == other.AccountId;

        public override bool Equals(object? obj) => obj is ProviderAccountKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Provider, AccountId);
    }
}
