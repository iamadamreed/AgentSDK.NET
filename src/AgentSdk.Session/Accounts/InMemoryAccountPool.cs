using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Session.Accounts;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="IAccountPool"/> using identity-cursor round-robin
/// selection, soft quota thresholds, expiring launch reservations, and absolute UTC cooldown windows.
/// </summary>
public sealed class InMemoryAccountPool : IAccountPool
{
    private readonly AccountPoolOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Dictionary<AccountKey, AccountEntryState> _entries = [];
    private readonly Dictionary<string, List<AccountEntryState>> _entriesByProvider = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastPickedAccountId = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, LeaseRecord> _activeLeases = [];
    private int _activeReservationCount;
    private int _activeCooldownCount;
    private long _earliestExpirationUtcTicks = long.MaxValue;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryAccountPool"/>.
    /// </summary>
    /// <param name="options">Optional pool scheduling and cooldown options.</param>
    /// <param name="timeProvider">Optional time provider supplying UTC timestamps.</param>
    public InMemoryAccountPool(AccountPoolOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new AccountPoolOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public void RegisterAccount(
        AgentProviderId provider,
        AccountId accountId,
        AccountStatus initialStatus = AccountStatus.Ready)
    {
        lock (_lock)
        {
            AccountKey key = new(provider.Value, accountId.Value);
            if (!_entries.ContainsKey(key))
            {
                AccountEntryState entry = new(provider, accountId, initialStatus);
                _entries[key] = entry;
                InsertSortedByAccountLocked(entry);
            }
        }
    }

    /// <inheritdoc />
    public bool TryAcquire(
        AgentProviderId provider,
        AccountId? preferredAccountId,
        IReadOnlySet<AccountId>? excludedAccounts,
        out AccountLease? lease,
        out DateTimeOffset? earliestRetryAtUtc)
    {
        string metricOutcome;
        bool acquired;

        lock (_lock)
        {
            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            PruneExpiredReservationsLocked(nowUtc);

            if (TryAcquirePreferredLocked(provider, preferredAccountId, excludedAccounts, nowUtc, out lease))
            {
                metricOutcome = "sticky";
                earliestRetryAtUtc = null;
                acquired = true;
            }
            else if (ShouldReturnPreferredFailureLocked(provider, preferredAccountId, excludedAccounts))
            {
                List<AccountEntryState>? providerEntries = _entriesByProvider.GetValueOrDefault(provider.Value);
                earliestRetryAtUtc = providerEntries is not null
                    ? GetEarliestRetryLocked(providerEntries, excludedAccounts, nowUtc)
                    : null;
                metricOutcome = "exhausted";
                acquired = false;
            }
            else
            {
                List<AccountEntryState>? providerEntries = _entriesByProvider.GetValueOrDefault(provider.Value);
                if (providerEntries is not null
                    && SelectBestEligibleLocked(provider.Value, providerEntries, excludedAccounts, nowUtc) is { } chosen)
                {
                    lease = AcquireEntryLocked(chosen, nowUtc);
                    earliestRetryAtUtc = null;
                    metricOutcome = "selected";
                    acquired = true;
                }
                else
                {
                    lease = null;
                    earliestRetryAtUtc = providerEntries is not null
                        ? GetEarliestRetryLocked(providerEntries, excludedAccounts, nowUtc)
                        : null;
                    metricOutcome = "exhausted";
                    acquired = false;
                }
            }
        }

        // Never attach AccountId or email tags to OTel metrics (cardinality & PII safety).
        AgentSdkDiagnostics.AccountPoolSelections.Add(
            1,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, provider.Value),
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.AccountPoolOutcomeTag, metricOutcome));

        return acquired;
    }

    /// <inheritdoc />
    public void ConfirmLaunchStarted(AccountLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        lock (_lock)
        {
            ref LeaseRecord record = ref CollectionsMarshal.GetValueRefOrNullRef(_activeLeases, lease.LeaseId);
            if (Unsafe.IsNullRef(ref record) || record.Confirmed)
            {
                return;
            }

            if (_entries.TryGetValue(record.Key, out AccountEntryState? entry))
            {
                if (RemoveReservation(entry, lease.LeaseId))
                {
                    _activeReservationCount--;
                }

                entry.ActiveSessions++;
            }

            record = record with { Confirmed = true };
        }
    }

    /// <inheritdoc />
    public void Release(AccountLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        lock (_lock)
        {
            if (!_activeLeases.Remove(lease.LeaseId, out LeaseRecord record))
            {
                return;
            }

            if (!_entries.TryGetValue(record.Key, out AccountEntryState? entry))
            {
                return;
            }

            if (record.Confirmed)
            {
                if (entry.ActiveSessions > 0)
                {
                    entry.ActiveSessions--;
                }
            }
            else if (RemoveReservation(entry, lease.LeaseId))
            {
                _activeReservationCount--;
            }
        }
    }

    /// <inheritdoc />
    public void RecordQuotaObservation(QuotaObservedEvent observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        lock (_lock)
        {
            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            AccountEntryState entry = GetOrCreateEntryLocked(observation.Provider, observation.AccountId);
            AccountQuotaSnapshot? previous = entry.Quota;

            if (IsSevenDayWindow(observation.LimitingWindow))
            {
                entry.Quota = new AccountQuotaSnapshot
                {
                    FiveHourUtilization = previous?.FiveHourUtilization,
                    FiveHourResetsAtUtc = previous?.FiveHourResetsAtUtc,
                    SevenDayUtilization = observation.Utilization,
                    SevenDayResetsAtUtc = observation.ResetsAtUtc,
                    Status = observation.Status,
                    ObservedAtUtc = nowUtc,
                };
            }
            else
            {
                entry.Quota = new AccountQuotaSnapshot
                {
                    FiveHourUtilization = observation.Utilization,
                    FiveHourResetsAtUtc = observation.ResetsAtUtc,
                    SevenDayUtilization = previous?.SevenDayUtilization,
                    SevenDayResetsAtUtc = previous?.SevenDayResetsAtUtc,
                    Status = observation.Status,
                    ObservedAtUtc = nowUtc,
                };
            }

            if (string.Equals(observation.Status, "rejected", StringComparison.OrdinalIgnoreCase))
            {
                DateTimeOffset blockedUntil = observation.ResetsAtUtc ?? (nowUtc + _options.DefaultCooldownDuration);
                MarkCooldownLocked(entry, blockedUntil, observation.LimitingWindow ?? "quota_rejected");
            }
        }
    }

    /// <inheritdoc />
    public void MarkCooldown(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset blockedUntilUtc,
        string? reason = null)
    {
        lock (_lock)
        {
            AccountEntryState entry = GetOrCreateEntryLocked(provider, accountId);
            MarkCooldownLocked(entry, blockedUntilUtc, reason);
        }
    }

    /// <inheritdoc />
    public void SetAccountStatus(
        AgentProviderId provider,
        AccountId accountId,
        AccountStatus status)
    {
        lock (_lock)
        {
            AccountEntryState entry = GetOrCreateEntryLocked(provider, accountId);
            entry.Status = status;
            if (status == AccountStatus.Ready)
            {
                if (entry.Cooldown is not null)
                {
                    _activeCooldownCount--;
                }

                entry.Cooldown = null;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<AccountPoolEntry> GetSnapshot(AgentProviderId? provider = null)
    {
        lock (_lock)
        {
            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            PruneExpiredReservationsLocked(nowUtc);

            if (provider is { } specificProvider)
            {
                if (!_entriesByProvider.TryGetValue(specificProvider.Value, out List<AccountEntryState>? providerEntries)
                    || providerEntries.Count == 0)
                {
                    return [];
                }

                AccountPoolEntry[] providerSnapshot = new AccountPoolEntry[providerEntries.Count];
                for (int i = 0; i < providerEntries.Count; i++)
                {
                    providerSnapshot[i] = ToSnapshotEntry(providerEntries[i]);
                }

                return providerSnapshot;
            }

            if (_entries.Count == 0)
            {
                return [];
            }

            List<AccountEntryState> items = new(_entries.Count);
            foreach (AccountEntryState entry in _entries.Values)
            {
                items.Add(entry);
            }

            items.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Provider.Value, b.Provider.Value);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.AccountId.Value, b.AccountId.Value);
            });

            AccountPoolEntry[] snapshot = new AccountPoolEntry[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                snapshot[i] = ToSnapshotEntry(items[i]);
            }

            return snapshot;
        }
    }

    private static AccountPoolEntry ToSnapshotEntry(AccountEntryState entry) =>
        new()
        {
            Provider = entry.Provider,
            AccountId = entry.AccountId,
            Status = entry.Status,
            ActiveSessions = entry.ActiveSessions,
            InFlightLaunches = entry.Reservations.Count,
            Quota = entry.Quota,
            Cooldown = entry.Cooldown,
            LastPickedAtUtc = entry.LastPickedAtUtc,
        };

    private AccountEntryState GetOrCreateEntryLocked(AgentProviderId provider, AccountId accountId)
    {
        AccountKey key = new(provider.Value, accountId.Value);
        if (!_entries.TryGetValue(key, out AccountEntryState? entry))
        {
            entry = new AccountEntryState(provider, accountId, AccountStatus.Ready);
            _entries[key] = entry;
            InsertSortedByAccountLocked(entry);
        }

        return entry;
    }

    private void InsertSortedByAccountLocked(AccountEntryState entry)
    {
        if (!_entriesByProvider.TryGetValue(entry.Provider.Value, out List<AccountEntryState>? list))
        {
            list = [];
            _entriesByProvider[entry.Provider.Value] = list;
        }

        int insertIndex = list.Count;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.CompareOrdinal(entry.AccountId.Value, list[i].AccountId.Value) < 0)
            {
                insertIndex = i;
                break;
            }
        }

        list.Insert(insertIndex, entry);
    }

    private void MarkCooldownLocked(AccountEntryState entry, DateTimeOffset blockedUntilUtc, string? reason)
    {
        int nextBackoff = (entry.Cooldown?.BackoffLevel ?? 0) + 1;
        DateTimeOffset effectiveUntil = entry.Cooldown is { } existing && existing.BlockedUntilUtc > blockedUntilUtc
            ? existing.BlockedUntilUtc
            : blockedUntilUtc;

        if (entry.Cooldown is null)
        {
            _activeCooldownCount++;
        }

        entry.Cooldown = new AccountCooldownState(effectiveUntil, reason, nextBackoff);
        if (effectiveUntil.UtcTicks < _earliestExpirationUtcTicks)
        {
            _earliestExpirationUtcTicks = effectiveUntil.UtcTicks;
        }

        if (entry.Status == AccountStatus.Ready)
        {
            entry.Status = AccountStatus.CoolingDown;
        }
    }

    private void PruneExpiredReservationsLocked(DateTimeOffset nowUtc)
    {
        if ((_activeReservationCount == 0 && _activeCooldownCount == 0)
            || nowUtc.UtcTicks < _earliestExpirationUtcTicks)
        {
            return;
        }

        long nowTicks = nowUtc.UtcTicks;
        long nextEarliest = long.MaxValue;

        foreach (AccountEntryState entry in _entries.Values)
        {
            for (int i = entry.Reservations.Count - 1; i >= 0; i--)
            {
                PendingReservation reservation = entry.Reservations[i];
                if (nowTicks >= reservation.ExpiresAtUtc.UtcTicks)
                {
                    entry.Reservations.RemoveAt(i);
                    _activeLeases.Remove(reservation.LeaseId);
                    _activeReservationCount--;
                }
                else if (reservation.ExpiresAtUtc.UtcTicks < nextEarliest)
                {
                    nextEarliest = reservation.ExpiresAtUtc.UtcTicks;
                }
            }

            if (entry.Cooldown is { } cooldown)
            {
                if (nowTicks >= cooldown.BlockedUntilUtc.UtcTicks)
                {
                    entry.Cooldown = null;
                    _activeCooldownCount--;
                    if (entry.Status == AccountStatus.CoolingDown)
                    {
                        entry.Status = AccountStatus.Ready;
                    }
                }
                else if (cooldown.BlockedUntilUtc.UtcTicks < nextEarliest)
                {
                    nextEarliest = cooldown.BlockedUntilUtc.UtcTicks;
                }
            }
        }

        _earliestExpirationUtcTicks = nextEarliest;
    }

    private bool TryAcquirePreferredLocked(
        AgentProviderId provider,
        AccountId? preferredAccountId,
        IReadOnlySet<AccountId>? excludedAccounts,
        DateTimeOffset nowUtc,
        out AccountLease? lease)
    {
        lease = null;
        if (preferredAccountId is not { } preferred)
        {
            return false;
        }

        if (excludedAccounts is not null && excludedAccounts.Contains(preferred))
        {
            return false;
        }

        AccountKey key = new(provider.Value, preferred.Value);
        if (!_entries.TryGetValue(key, out AccountEntryState? entry) || !IsEligibleLocked(entry, nowUtc))
        {
            return false;
        }

        lease = AcquireEntryLocked(entry, nowUtc);
        return true;
    }

    private bool ShouldReturnPreferredFailureLocked(
        AgentProviderId provider,
        AccountId? preferredAccountId,
        IReadOnlySet<AccountId>? excludedAccounts)
    {
        if (preferredAccountId is not { } preferred)
        {
            return false;
        }

        if (excludedAccounts is not null && excludedAccounts.Contains(preferred))
        {
            return false;
        }

        return _entries.ContainsKey(new AccountKey(provider.Value, preferred.Value));
    }

    private AccountEntryState? SelectBestEligibleLocked(
        string providerKey,
        List<AccountEntryState> sortedCandidates,
        IReadOnlySet<AccountId>? excludedAccounts,
        DateTimeOffset nowUtc)
    {
        if (sortedCandidates.Count == 0)
        {
            return null;
        }

        int startIndex = FindRoundRobinStartIndex(providerKey, sortedCandidates);
        AccountEntryState? best = null;
        double bestUtil = 0.0;

        for (int offset = 0; offset < sortedCandidates.Count; offset++)
        {
            AccountEntryState candidate = sortedCandidates[(startIndex + offset) % sortedCandidates.Count];
            if (excludedAccounts is not null && excludedAccounts.Contains(candidate.AccountId))
            {
                continue;
            }

            if (!IsEligibleLocked(candidate, nowUtc))
            {
                continue;
            }

            double util = EffectiveUtilization(candidate.Quota?.FiveHourUtilization, candidate.Quota?.FiveHourResetsAtUtc, nowUtc);
            if (best is null || util < bestUtil)
            {
                best = candidate;
                bestUtil = util;
            }
        }

        return best;
    }

    private int FindRoundRobinStartIndex(string providerKey, List<AccountEntryState> sortedEligible)
    {
        if (!_lastPickedAccountId.TryGetValue(providerKey, out string? lastPicked))
        {
            return 0;
        }

        for (int i = 0; i < sortedEligible.Count; i++)
        {
            if (string.CompareOrdinal(sortedEligible[i].AccountId.Value, lastPicked) > 0)
            {
                return i;
            }
        }

        return 0;
    }

    private bool IsEligibleLocked(AccountEntryState entry, DateTimeOffset nowUtc)
    {
        if (entry.Cooldown is { } cooldown && nowUtc >= cooldown.BlockedUntilUtc)
        {
            entry.Cooldown = null;
            _activeCooldownCount--;
            if (entry.Status == AccountStatus.CoolingDown)
            {
                entry.Status = AccountStatus.Ready;
            }
        }

        if (entry.Status != AccountStatus.Ready || entry.Cooldown is not null)
        {
            return false;
        }

        double eff5h = EffectiveUtilization(entry.Quota?.FiveHourUtilization, entry.Quota?.FiveHourResetsAtUtc, nowUtc);
        double eff7d = EffectiveUtilization(entry.Quota?.SevenDayUtilization, entry.Quota?.SevenDayResetsAtUtc, nowUtc);
        if (eff5h >= _options.SoftUtilizationThreshold || eff7d >= _options.SoftUtilizationThreshold)
        {
            return false;
        }

        if (_options.MaxConcurrentSessionsPerAccount is { } max
            && (entry.ActiveSessions + entry.Reservations.Count) >= max)
        {
            return false;
        }

        return true;
    }

    private AccountLease AcquireEntryLocked(AccountEntryState entry, DateTimeOffset nowUtc)
    {
        Guid leaseId = Guid.NewGuid();
        DateTimeOffset expiresAtUtc = nowUtc + _options.InFlightLaunchReservationTimeout;
        entry.Reservations.Add(new PendingReservation(leaseId, expiresAtUtc));
        _activeReservationCount++;
        if (expiresAtUtc.UtcTicks < _earliestExpirationUtcTicks)
        {
            _earliestExpirationUtcTicks = expiresAtUtc.UtcTicks;
        }

        _activeLeases[leaseId] = new LeaseRecord(new AccountKey(entry.Provider.Value, entry.AccountId.Value), Confirmed: false);
        entry.LastPickedAtUtc = nowUtc;
        _lastPickedAccountId[entry.Provider.Value] = entry.AccountId.Value;

        return new AccountLease(entry.Provider, entry.AccountId, leaseId, nowUtc);
    }

    private DateTimeOffset? GetEarliestRetryLocked(
        List<AccountEntryState> entries,
        IReadOnlySet<AccountId>? excludedAccounts,
        DateTimeOffset nowUtc)
    {
        DateTimeOffset? earliest = null;

        foreach (AccountEntryState entry in entries)
        {
            if (excludedAccounts is not null && excludedAccounts.Contains(entry.AccountId))
            {
                continue;
            }

            if (entry.Cooldown is { } cooldown && cooldown.BlockedUntilUtc > nowUtc)
            {
                earliest = MinTimestamp(earliest, cooldown.BlockedUntilUtc);
            }

            if (entry.Quota is not { } quota)
            {
                continue;
            }

            if (quota.FiveHourResetsAtUtc is { } reset5h
                && reset5h > nowUtc
                && (quota.FiveHourUtilization ?? 0.0) >= _options.SoftUtilizationThreshold)
            {
                earliest = MinTimestamp(earliest, reset5h);
            }

            if (quota.SevenDayResetsAtUtc is { } reset7d
                && reset7d > nowUtc
                && (quota.SevenDayUtilization ?? 0.0) >= _options.SoftUtilizationThreshold)
            {
                earliest = MinTimestamp(earliest, reset7d);
            }
        }

        if (earliest is not null && _options.ResetRecoveryJitterMax > TimeSpan.Zero)
        {
            long jitterTicks = Random.Shared.NextInt64(0, _options.ResetRecoveryJitterMax.Ticks + 1);
            earliest = earliest.Value.AddTicks(jitterTicks);
        }

        return earliest;
    }

    private static DateTimeOffset MinTimestamp(DateTimeOffset? current, DateTimeOffset candidate) =>
        current is null || candidate < current.Value ? candidate : current.Value;

    private static double EffectiveUtilization(double? utilization, DateTimeOffset? resetsAtUtc, DateTimeOffset nowUtc) =>
        resetsAtUtc is { } reset && nowUtc >= reset ? 0.0 : utilization ?? 0.0;

    private static bool IsSevenDayWindow(string? limitingWindow) =>
        !string.IsNullOrEmpty(limitingWindow)
        && (limitingWindow.Contains("seven", StringComparison.OrdinalIgnoreCase)
            || limitingWindow.Contains("7d", StringComparison.OrdinalIgnoreCase)
            || limitingWindow.Contains("weekly", StringComparison.OrdinalIgnoreCase));

    private static bool RemoveReservation(AccountEntryState entry, Guid leaseId)
    {
        for (int i = entry.Reservations.Count - 1; i >= 0; i--)
        {
            if (entry.Reservations[i].LeaseId == leaseId)
            {
                entry.Reservations.RemoveAt(i);
                return true;
            }
        }

        return false;
    }

    private readonly struct AccountKey(string provider, string accountId) : IEquatable<AccountKey>
    {
        private readonly string _provider = provider;
        private readonly string _accountId = accountId;

        public bool Equals(AccountKey other) =>
            string.Equals(_provider, other._provider, StringComparison.Ordinal)
            && string.Equals(_accountId, other._accountId, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is AccountKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_provider, _accountId);
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct PendingReservation(Guid LeaseId, DateTimeOffset ExpiresAtUtc);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LeaseRecord(AccountKey Key, bool Confirmed);

    private sealed class AccountEntryState(AgentProviderId provider, AccountId accountId, AccountStatus status)
    {
        public AgentProviderId Provider { get; } = provider;
        public AccountId AccountId { get; } = accountId;
        public AccountStatus Status { get; set; } = status;
        public int ActiveSessions { get; set; }
        public List<PendingReservation> Reservations { get; } = [];
        public AccountQuotaSnapshot? Quota { get; set; }
        public AccountCooldownState? Cooldown { get; set; }
        public DateTimeOffset? LastPickedAtUtc { get; set; }
    }
}
