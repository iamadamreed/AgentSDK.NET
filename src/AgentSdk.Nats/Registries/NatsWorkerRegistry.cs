using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Registries;

/// <summary>
/// JetStream KV-backed worker presence registry storing capability advertisements and TTL heartbeats
/// inside <c>&lt;P&gt;_WORKERS</c>, with live limit-marker watching, periodic sweeping, and epoch-fenced takeover.
/// </summary>
public sealed class NatsWorkerRegistry : IAsyncDisposable
{
    private static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(15);

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, WorkerId> _knownWorkers = new(StringComparer.Ordinal);
    private readonly Lock _watchGate = new();

    private CancellationTokenSource? _watchCts;
    private Task? _watchTask;
    private Task? _sweepTask;

    /// <summary>
    /// Raised when a watched or swept worker is confirmed dead (deleted, purged, TTL-expired, or heartbeat expired)
    /// after double-checking <c>&lt;P&gt;_WORKERS</c> via <c>TryGetEntryAsync</c>.
    /// </summary>
    [SuppressMessage(
        "Design",
        "MA0046:Use EventHandler<T> to declare events",
        Justification = "Compact (workerId) callback signature matches NatsCapabilityRegistry conventions.")]
    public event Action<WorkerId>? WorkerLost;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsWorkerRegistry"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="provisioner">Fabric provisioner owning KV context.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for heartbeat records.</param>
    /// <param name="timeProvider">Optional time provider for heartbeat expiration checks.</param>
    public NatsWorkerRegistry(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _connection = connection;
        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Writes or refreshes a worker heartbeat record in <c>&lt;P&gt;_WORKERS</c>.
    /// </summary>
    /// <param name="advertisement">Worker capability and slot advertisement.</param>
    /// <param name="os">Optional normalized operating system token.</param>
    /// <param name="profile">Optional logical profile token.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task UpsertHeartbeatAsync(
        WorkerCapabilityAdvertisement advertisement,
        string? os = null,
        string? profile = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(advertisement);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        NatsWorkerHeartbeatRecord record = new(advertisement, _timeProvider.GetUtcNow(), os, profile);
        string key = SubjectRegistry.SanitizeToken(advertisement.WorkerId.Value);
        byte[] payload = _serializer.Serialize(record).ToArray();
        await store.PutAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
        _knownWorkers[key] = advertisement.WorkerId;
    }

    /// <summary>
    /// Returns the active heartbeat record for <paramref name="workerId"/>, or <see langword="null"/>
    /// if absent, deleted, or expired.
    /// </summary>
    /// <param name="workerId">Target worker identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<NatsWorkerHeartbeatRecord?> GetWorkerAsync(WorkerId workerId, CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SubjectRegistry.SanitizeToken(workerId.Value);
        NatsWorkerHeartbeatRecord? record = await ReadRecordAsync(store, key, ct).ConfigureAwait(false);
        if (IsActive(record, _timeProvider.GetUtcNow()))
        {
            _knownWorkers[key] = record!.Advertisement.WorkerId;
            return record;
        }

        return null;
    }

    /// <summary>
    /// Double-checks whether <paramref name="workerId"/> currently holds a live, non-expired heartbeat
    /// entry in <c>&lt;P&gt;_WORKERS</c> using <c>TryGetEntryAsync</c>.
    /// </summary>
    /// <param name="workerId">Target worker identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> IsWorkerLiveAsync(WorkerId workerId, CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SubjectRegistry.SanitizeToken(workerId.Value);
        NatsWorkerHeartbeatRecord? record = await TryReadRecordAsync(store, key, ct).ConfigureAwait(false);
        return IsActive(record, _timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Lists all non-expired worker heartbeat records sorted by worker identifier.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<NatsWorkerHeartbeatRecord>> ListActiveWorkersAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<NatsWorkerHeartbeatRecord> workers = [];

        try
        {
            await foreach (string key in store.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
            {
                NatsWorkerHeartbeatRecord? record = await ReadRecordAsync(store, key, ct).ConfigureAwait(false);
                if (IsActive(record, now))
                {
                    _knownWorkers[key] = record!.Advertisement.WorkerId;
                    workers.Add(record);
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            return [];
        }

        workers.Sort(static (a, b) =>
            string.CompareOrdinal(a.Advertisement.WorkerId.Value, b.Advertisement.WorkerId.Value));
        return workers;
    }

    /// <summary>
    /// Lists all active workers projected as <see cref="WorkerNodeInfo"/> descriptors.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<WorkerNodeInfo>> ListWorkerNodeInfosAsync(CancellationToken ct = default)
    {
        IReadOnlyList<NatsWorkerHeartbeatRecord> workers = await ListActiveWorkersAsync(ct).ConfigureAwait(false);
        List<WorkerNodeInfo> nodes = new(workers.Count);
        foreach (NatsWorkerHeartbeatRecord record in workers)
        {
            WorkerCapabilityAdvertisement adv = record.Advertisement;
            nodes.Add(new WorkerNodeInfo
            {
                WorkerId = adv.WorkerId,
                SupportedProviders = adv.SupportedProviders,
                PlacementTags = adv.PlacementTags,
                HostCapabilities = adv.HostCapabilities,
                MaxConcurrency = adv.MaxConcurrency,
                ActiveSlots = adv.ActiveSlots,
                LastHeartbeatUtc = record.LastHeartbeatUtc,
            });
        }

        return nodes;
    }

    /// <summary>
    /// Deletes a worker's heartbeat entry from <c>&lt;P&gt;_WORKERS</c>.
    /// </summary>
    /// <param name="workerId">Target worker identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task RemoveWorkerAsync(WorkerId workerId, CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SubjectRegistry.SanitizeToken(workerId.Value);
        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
        _knownWorkers.TryRemove(key, out _);
    }

    /// <summary>
    /// Attempts to take over orphaned non-closed sessions owned by <paramref name="deadWorkerId"/>
    /// by advancing each session's <see cref="SessionSnapshot.WorkerEpoch"/> via
    /// <see cref="NatsSessionRegistry.TryAdvanceWorkerEpochAsync"/>. Always double-checks
    /// <c>&lt;P&gt;_WORKERS</c> via <c>TryGetEntryAsync</c> so healthy workers are never fenced.
    /// </summary>
    /// <param name="deadWorkerId">Worker suspected of crashing or expiring.</param>
    /// <param name="candidateSessionIds">Sessions previously attributed to <paramref name="deadWorkerId"/>.</param>
    /// <param name="sessionRegistry">Session registry enforcing monotonic epoch fencing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated session snapshots whose worker epoch was advanced.</returns>
    public async Task<IReadOnlyList<SessionSnapshot>> TakeoverOrphanedSessionsAsync(
        WorkerId deadWorkerId,
        IReadOnlyList<SessionId> candidateSessionIds,
        NatsSessionRegistry sessionRegistry,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidateSessionIds);
        ArgumentNullException.ThrowIfNull(sessionRegistry);

        if (candidateSessionIds.Count == 0 || await IsWorkerLiveAsync(deadWorkerId, ct).ConfigureAwait(false))
        {
            return [];
        }

        List<SessionSnapshot> takenOver = [];
        foreach (SessionId sessionId in candidateSessionIds)
        {
            SessionSnapshot? updated = await TryFenceOrphanSessionAsync(deadWorkerId, sessionId, sessionRegistry, ct)
                .ConfigureAwait(false);
            if (updated is not null)
            {
                takenOver.Add(updated);
            }
        }

        return takenOver;
    }

    /// <summary>
    /// Scans all known workers and returns any whose heartbeat entry is missing, deleted, purged,
    /// or expired after double-checking via <c>TryGetEntryAsync</c>, raising <see cref="WorkerLost"/>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<WorkerId>> SweepDeadWorkersAsync(CancellationToken ct = default)
    {
        List<WorkerId> dead = [];
        foreach (KeyValuePair<string, WorkerId> pair in _knownWorkers)
        {
            if (await IsWorkerLiveAsync(pair.Value, ct).ConfigureAwait(false))
            {
                continue;
            }

            if (_knownWorkers.TryRemove(pair.Key, out WorkerId removed))
            {
                dead.Add(removed);
                WorkerLost?.Invoke(removed);
            }
        }

        return dead;
    }

    /// <summary>
    /// Starts a continuous watcher on <c>&lt;P&gt;_WORKERS</c> reacting to delete, purge, and TTL-expiry
    /// limit markers (<c>OnNoData</c> always returns <see langword="false"/>), alongside an optional
    /// periodic sweep verifying heartbeat expirations.
    /// </summary>
    /// <param name="onWorkerLost">Optional asynchronous callback invoked when a worker is confirmed dead.</param>
    /// <param name="sweepInterval">
    /// Interval between periodic sweeps. Defaults to 15 seconds when <see langword="null"/>; pass
    /// <see cref="TimeSpan.Zero"/> to disable the periodic sweep.
    /// </param>
    /// <param name="ct">Cancellation token stopping the background watch and sweep loops.</param>
    public async Task StartWatchingAsync(
        Func<WorkerId, CancellationToken, Task>? onWorkerLost = null,
        TimeSpan? sweepInterval = null,
        CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        TimeSpan effectiveInterval = sweepInterval ?? DefaultSweepInterval;

        using (_watchGate.EnterScope())
        {
            if (_watchTask is not null)
            {
                return;
            }

            _watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken watchToken = _watchCts.Token;
            _watchTask = Task.Run(() => RunWatchLoopAsync(store, onWorkerLost, watchToken), CancellationToken.None);
            if (effectiveInterval > TimeSpan.Zero)
            {
                _sweepTask = Task.Run(() => RunSweepLoopAsync(effectiveInterval, onWorkerLost, watchToken), CancellationToken.None);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? watchTask;
        Task? sweepTask;

        using (_watchGate.EnterScope())
        {
            cts = _watchCts;
            watchTask = _watchTask;
            sweepTask = _sweepTask;
            _watchCts = null;
            _watchTask = null;
            _sweepTask = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        await AwaitBackgroundTaskQuietlyAsync(watchTask).ConfigureAwait(false);
        await AwaitBackgroundTaskQuietlyAsync(sweepTask).ConfigureAwait(false);
        cts?.Dispose();
    }

    /// <summary>Gets the underlying NATS connection associated with this registry.</summary>
    internal INatsConnection Connection => _connection;

    private async Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.WorkersBucket, ct).ConfigureAwait(false);

    private async Task<SessionSnapshot?> TryFenceOrphanSessionAsync(
        WorkerId deadWorkerId,
        SessionId sessionId,
        NatsSessionRegistry sessionRegistry,
        CancellationToken ct)
    {
        (SessionSnapshot? existing, _) = await sessionRegistry.GetEntryAsync(sessionId, ct).ConfigureAwait(false);
        if (existing is null || existing.State == SessionState.Closed)
        {
            return null;
        }

        if (await IsWorkerLiveAsync(deadWorkerId, ct).ConfigureAwait(false))
        {
            return null;
        }

        (bool advanced, SessionSnapshot? updated, _) = await sessionRegistry
            .TryAdvanceWorkerEpochAsync(sessionId, existing.WorkerEpoch, ct)
            .ConfigureAwait(false);
        return advanced ? updated : null;
    }

    private async Task RunWatchLoopAsync(
        INatsKVStore store,
        Func<WorkerId, CancellationToken, Task>? onWorkerLost,
        CancellationToken ct)
    {
        // Returning false from OnNoData is mandatory so watching continues after the initial snapshot.
        NatsKVWatchOpts opts = new()
        {
            OnNoData = static _ => ValueTask.FromResult(false),
        };

        try
        {
            await foreach (NatsKVEntry<byte[]> entry in store
                .WatchAsync(NatsRawSerializer<byte[]>.Default, opts, ct)
                .ConfigureAwait(false))
            {
                await HandleWatchEntryAsync(entry, onWorkerLost, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task HandleWatchEntryAsync(
        NatsKVEntry<byte[]> entry,
        Func<WorkerId, CancellationToken, Task>? onWorkerLost,
        CancellationToken ct)
    {
        if (entry.Operation == NatsKVOperation.Put && entry.Value is { Length: > 0 } bytes)
        {
            NatsWorkerHeartbeatRecord record = _serializer.Deserialize<NatsWorkerHeartbeatRecord>(bytes);
            _knownWorkers[entry.Key] = record.Advertisement.WorkerId;
            return;
        }

        if (entry.Operation is not (NatsKVOperation.Del or NatsKVOperation.Purge))
        {
            return;
        }

        WorkerId candidate = _knownWorkers.TryGetValue(entry.Key, out WorkerId known)
            ? known
            : new WorkerId(entry.Key);

        // Double-check live status via TryGetEntryAsync so a concurrent re-heartbeat is never fenced.
        if (await IsWorkerLiveAsync(candidate, ct).ConfigureAwait(false))
        {
            return;
        }

        _knownWorkers.TryRemove(entry.Key, out _);
        WorkerLost?.Invoke(candidate);
        if (onWorkerLost is not null)
        {
            await onWorkerLost(candidate, ct).ConfigureAwait(false);
        }
    }

    private async Task RunSweepLoopAsync(
        TimeSpan interval,
        Func<WorkerId, CancellationToken, Task>? onWorkerLost,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, _timeProvider, ct).ConfigureAwait(false);
                IReadOnlyList<WorkerId> dead = await SweepDeadWorkersAsync(ct).ConfigureAwait(false);
                if (onWorkerLost is null)
                {
                    continue;
                }

                foreach (WorkerId workerId in dead)
                {
                    await onWorkerLost(workerId, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task<NatsWorkerHeartbeatRecord?> TryReadRecordAsync(
        INatsKVStore store,
        string key,
        CancellationToken ct)
    {
        NatsResult<NatsKVEntry<byte[]>> entry = await store
            .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);
        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return null;
        }

        return _serializer.Deserialize<NatsWorkerHeartbeatRecord>(bytes);
    }

    private static async Task AwaitBackgroundTaskQuietlyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
#pragma warning disable VSTHRD003 // Awaiting our own background watch/sweep task during disposal.
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<NatsWorkerHeartbeatRecord?> ReadRecordAsync(
        INatsKVStore store,
        string key,
        CancellationToken ct)
    {
        try
        {
            NatsKVEntry<byte[]> entry = await store
                .GetEntryAsync(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            if (entry.Operation != NatsKVOperation.Put || entry.Value is null)
            {
                return null;
            }

            return _serializer.Deserialize<NatsWorkerHeartbeatRecord>(entry.Value);
        }
        catch (NatsKVKeyNotFoundException)
        {
            return null;
        }
        catch (NatsKVKeyDeletedException)
        {
            return null;
        }
    }

    private static bool IsActive(NatsWorkerHeartbeatRecord? record, DateTimeOffset now) =>
        record is not null && record.Advertisement.HeartbeatExpiresAtUtc > now;
}
