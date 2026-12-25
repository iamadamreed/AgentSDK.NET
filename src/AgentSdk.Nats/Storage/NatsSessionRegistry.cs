using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Session.Storage;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// JetStream KV-backed <see cref="ISessionRegistry"/> storing session projections in
/// <c>&lt;P&gt;_SESSIONS</c> with optimistic revision-based compare-and-swap updates.
/// </summary>
public sealed class NatsSessionRegistry : ISessionRegistry
{
    private const int WrongLastSequenceErrCode = 10071;
    private const int MaxEpochFenceCasAttempts = 5;

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsSessionRegistry"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="provisioner">Fabric provisioner owning KV context.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for <see cref="SessionSnapshot"/> payloads.</param>
    public NatsSessionRegistry(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _connection = connection;
        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
    }

    /// <inheritdoc />
    public async Task SaveAsync(SessionSnapshot snapshot, CancellationToken ct = default)
    {
        _ = await SaveWithEpochFenceAsync(snapshot, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists <paramref name="snapshot"/> using revision-based compare-and-swap while rejecting stale
    /// <see cref="SessionSnapshot.WorkerEpoch"/> writes from fenced zombie workers.
    /// </summary>
    /// <param name="snapshot">The snapshot payload to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resulting KV revision.</returns>
    /// <exception cref="SessionConflictException">
    /// Thrown when a persisted snapshot has a newer <see cref="SessionSnapshot.WorkerEpoch"/> or CAS retries are exhausted.
    /// </exception>
    public async Task<ulong> SaveWithEpochFenceAsync(SessionSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        (bool saved, ulong revision) = await TrySaveWithEpochFenceAsync(snapshot, ct).ConfigureAwait(false);
        if (!saved)
        {
            throw new SessionConflictException(
                snapshot.SessionId,
                $"Snapshot write for session '{snapshot.SessionId.Value}' with worker epoch {snapshot.WorkerEpoch} " +
                $"was rejected by epoch/revision fence (current revision {revision}).");
        }

        return revision;
    }

    /// <summary>
    /// Attempts to persist <paramref name="snapshot"/> via CAS while enforcing monotonic
    /// <see cref="SessionSnapshot.WorkerEpoch"/> fencing.
    /// </summary>
    /// <param name="snapshot">The snapshot payload to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the write succeeded and the resulting or observed KV revision.</returns>
    public async Task<(bool Saved, ulong Revision)> TrySaveWithEpochFenceAsync(
        SessionSnapshot snapshot,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        ulong lastObservedRevision = 0;
        for (int attempt = 0; attempt < MaxEpochFenceCasAttempts; attempt++)
        {
            (SessionSnapshot? existing, ulong revision) = await GetEntryAsync(snapshot.SessionId, ct)
                .ConfigureAwait(false);
            lastObservedRevision = revision;

            if (existing is not null && snapshot.WorkerEpoch < existing.WorkerEpoch)
            {
                return (false, revision);
            }

            (bool saved, ulong newRevision) = await TrySaveCompareAndSwapAsync(snapshot, revision, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                return (true, newRevision);
            }
        }

        return (false, lastObservedRevision);
    }

    /// <summary>
    /// Atomically increments <see cref="SessionSnapshot.WorkerEpoch"/> when the persisted epoch matches
    /// <paramref name="expectedWorkerEpoch"/>.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="expectedWorkerEpoch">Expected current worker epoch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the epoch was incremented, the updated (or observed) snapshot, and the KV revision.</returns>
    public async Task<(bool Advanced, SessionSnapshot? Snapshot, ulong Revision)> TryAdvanceWorkerEpochAsync(
        SessionId sessionId,
        ulong expectedWorkerEpoch,
        CancellationToken ct = default)
    {
        (SessionSnapshot? existing, ulong revision) = await GetEntryAsync(sessionId, ct).ConfigureAwait(false);
        if (existing is null || existing.WorkerEpoch != expectedWorkerEpoch)
        {
            return (false, existing, revision);
        }

        SessionSnapshot updated = existing with { WorkerEpoch = checked(expectedWorkerEpoch + 1) };
        (bool saved, ulong newRevision) = await TrySaveCompareAndSwapAsync(updated, revision, ct)
            .ConfigureAwait(false);
        return saved
            ? (true, updated, newRevision)
            : (false, existing, revision);
    }

    /// <summary>
    /// Attempts to create (when <paramref name="expectedRevision"/> is <c>0</c>) or compare-and-swap update
    /// a session snapshot at <paramref name="expectedRevision"/>.
    /// </summary>
    /// <param name="snapshot">The snapshot payload to persist.</param>
    /// <param name="expectedRevision">Expected KV revision (<c>0</c> to require non-existence).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A tuple indicating whether the write won the CAS race and the resulting revision.</returns>
    public async Task<(bool Saved, ulong Revision)> TrySaveCompareAndSwapAsync(
        SessionSnapshot snapshot,
        ulong expectedRevision,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SubjectRegistry.SanitizeToken(snapshot.SessionId.Value);
        byte[] payload = _serializer.Serialize(snapshot).ToArray();

        try
        {
            ulong revision = expectedRevision == 0
                ? await store.CreateAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false)
                : await store.UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
            return (true, revision);
        }
        catch (NatsKVCreateException)
        {
            return (false, 0);
        }
        catch (NatsKVWrongLastRevisionException)
        {
            return (false, 0);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            return (false, 0);
        }
    }

    /// <summary>
    /// Retrieves a session snapshot alongside its current KV revision number.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshot and KV revision, or <c>(null, 0)</c> when absent or deleted.</returns>
    public async Task<(SessionSnapshot? Snapshot, ulong Revision)> GetEntryAsync(
        SessionId sessionId,
        CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SubjectRegistry.SanitizeToken(sessionId.Value);
        return await ReadKeyEntryAsync(store, key, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SessionSnapshot?> GetAsync(SessionId sessionId, CancellationToken ct = default)
    {
        (SessionSnapshot? snapshot, _) = await GetEntryAsync(sessionId, ct).ConfigureAwait(false);
        return snapshot;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionSummary>> ListAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        List<SessionSummary> results = [];

        try
        {
            await foreach (string key in store.GetKeysAsync(cancellationToken: ct).ConfigureAwait(false))
            {
                (SessionSnapshot? snapshot, _) = await ReadKeyEntryAsync(store, key, ct).ConfigureAwait(false);
                if (snapshot is null || !MatchesFilter(snapshot, filter))
                {
                    continue;
                }

                results.Add(ToSummary(snapshot));
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            return [];
        }

        results.Sort(static (a, b) =>
        {
            int timeCmp = b.UpdatedAtUtc.CompareTo(a.UpdatedAtUtc);
            return timeCmp != 0
                ? timeCmp
                : string.CompareOrdinal(a.SessionId.Value, b.SessionId.Value);
        });

        return results;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(SessionId sessionId, CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = SubjectRegistry.SanitizeToken(sessionId.Value);
        (SessionSnapshot? existing, _) = await ReadKeyEntryAsync(store, key, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return false;
        }

        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Gets the underlying NATS connection associated with this registry.</summary>
    internal INatsConnection Connection => _connection;

    private async Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.SessionsBucket, ct).ConfigureAwait(false);

    private async Task<(SessionSnapshot? Snapshot, ulong Revision)> ReadKeyEntryAsync(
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
                return (null, 0);
            }

            SessionSnapshot snapshot = _serializer.Deserialize<SessionSnapshot>(entry.Value);
            return (snapshot, entry.Revision);
        }
        catch (NatsKVKeyNotFoundException)
        {
            return (null, 0);
        }
        catch (NatsKVKeyDeletedException)
        {
            return (null, 0);
        }
    }

    private static bool MatchesFilter(SessionSnapshot snapshot, SessionFilter? filter)
    {
        if (filter is null)
        {
            return true;
        }

        if (filter.RunId.HasValue && snapshot.RunId != filter.RunId)
        {
            return false;
        }

        if (filter.Provider.HasValue && snapshot.Provider != filter.Provider.Value)
        {
            return false;
        }

        if (filter.State.HasValue && snapshot.State != filter.State.Value)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(filter.AgentSlug)
            && !string.Equals(snapshot.AgentSlug, filter.AgentSlug, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static SessionSummary ToSummary(SessionSnapshot snapshot) => new()
    {
        SessionId = snapshot.SessionId,
        Provider = snapshot.Provider,
        AgentSlug = snapshot.AgentSlug,
        State = snapshot.State,
        LastSequence = snapshot.LastSequence,
        CompletedTurns = snapshot.CompletedTurns,
        TotalSpentUsd = snapshot.TotalSpentUsd,
        UpdatedAtUtc = snapshot.UpdatedAtUtc,
    };
}
