using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Registries;

/// <summary>
/// JetStream KV-backed worker presence registry storing capability advertisements and TTL heartbeats
/// inside <c>&lt;P&gt;_WORKERS</c>.
/// </summary>
public sealed class NatsWorkerRegistry
{
    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;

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
        return IsActive(record, _timeProvider.GetUtcNow()) ? record : null;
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
                    workers.Add(record!);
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
    }

    /// <summary>Gets the underlying NATS connection associated with this registry.</summary>
    internal INatsConnection Connection => _connection;

    private async Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.WorkersBucket, ct).ConfigureAwait(false);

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
