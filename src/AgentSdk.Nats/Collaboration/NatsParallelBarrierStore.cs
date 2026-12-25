using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Collaboration;

/// <summary>
/// KV compare-and-swap store managing parallel subagent join barriers at <c>barrier.&lt;groupId&gt;</c>
/// in <c>&lt;P&gt;_META</c>. Supports <c>all</c> and <c>quorum</c> (including unreachable-quorum early wake)
/// policies and guarantees a single-winner wake trigger with deterministic <c>Nats-Msg-Id = barrier-wake-{groupId}</c>.
/// </summary>
public sealed class NatsParallelBarrierStore
{
    /// <summary>Prefix for deterministic barrier wake JetStream message identifiers.</summary>
    public const string BarrierWakeMsgIdPrefix = "barrier-wake-";

    private const int WrongLastSequenceErrCode = 10071;
    private const int MaxCasAttempts = 32;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private INatsKVStore? _metaStore;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsParallelBarrierStore"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner providing KV context.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe serializer backed by <c>NatsJsonContext</c>.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public NatsParallelBarrierStore(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Returns the KV key used in <c>&lt;P&gt;_META</c> for <paramref name="groupId"/>.</summary>
    /// <param name="groupId">Parallel group identifier.</param>
    /// <returns>The sanitized KV key (<c>barrier.&lt;groupId&gt;</c>).</returns>
    public static string BarrierKey(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        return string.Concat("barrier.", SubjectRegistry.SanitizeToken(groupId));
    }

    /// <summary>Returns the deterministic JetStream wake message ID (<c>barrier-wake-{groupId}</c>).</summary>
    /// <param name="groupId">Parallel group identifier.</param>
    /// <returns>The deterministic wake <c>Nats-Msg-Id</c>.</returns>
    public static string BarrierWakeMessageId(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        return string.Concat(BarrierWakeMsgIdPrefix, groupId);
    }

    /// <summary>
    /// Atomically creates a new barrier entry in <c>&lt;P&gt;_META</c> before any child work items are enqueued.
    /// </summary>
    /// <param name="groupId">Unique parallel group identifier.</param>
    /// <param name="parentSessionId">Parent session awaiting the group.</param>
    /// <param name="rootRunId">Owning root run identifier.</param>
    /// <param name="childIds">Unique child identifiers belonging to the group.</param>
    /// <param name="joinPolicy">Join policy (<c>"all"</c> or <c>"quorum"</c>).</param>
    /// <param name="quorum">Optional quorum threshold when <paramref name="joinPolicy"/> is <c>"quorum"</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persisted initial <see cref="NatsBarrierState"/>.</returns>
    public async Task<NatsBarrierState> CreateBarrierAsync(
        string groupId,
        SessionId parentSessionId,
        RunId rootRunId,
        IReadOnlyList<string> childIds,
        string joinPolicy,
        int? quorum = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(childIds);

        List<string> validatedChildren = ValidateUniqueChildIds(childIds);
        (string normalizedPolicy, int requiredCount) = ValidateJoinPolicy(joinPolicy, quorum, validatedChildren.Count);

        NatsBarrierState state = new(
            GroupId: groupId,
            ParentSessionId: parentSessionId.Value,
            RootRunId: rootRunId.Value,
            JoinPolicy: normalizedPolicy,
            RequiredCount: requiredCount,
            TotalCount: validatedChildren.Count,
            ChildIds: validatedChildren,
            SucceededChildIds: [],
            FailedChildIds: [],
            WakeEmitted: false,
            IsEarlyUnreachableWake: false,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = BarrierKey(groupId);
        byte[] payload = _serializer.Serialize(state).ToArray();

        try
        {
            _ = await store.CreateAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
            return state;
        }
        catch (NatsKVCreateException ex)
        {
            throw new InvalidOperationException($"Barrier '{groupId}' already exists.", ex);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            throw new InvalidOperationException($"Barrier '{groupId}' already exists.", ex);
        }
    }

    /// <summary>
    /// Reads the current persisted state for <paramref name="groupId"/>, or <see langword="null"/> if absent.
    /// </summary>
    /// <param name="groupId">Parallel group identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persisted <see cref="NatsBarrierState"/>, or <see langword="null"/>.</returns>
    public async Task<NatsBarrierState?> GetBarrierAsync(string groupId, CancellationToken ct = default)
    {
        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        (NatsBarrierState? state, _) = await ReadBarrierEntryAsync(store, BarrierKey(groupId), ct)
            .ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// Atomically records completion of <paramref name="childId"/> via KV compare-and-swap.
    /// Exactly one caller transitions <see cref="NatsBarrierState.WakeEmitted"/> to <see langword="true"/>
    /// and receives <c>ShouldEmitWake = true</c> alongside <c>barrier-wake-{groupId}</c>.
    /// </summary>
    /// <param name="groupId">Parallel group identifier.</param>
    /// <param name="childId">Completing child identifier.</param>
    /// <param name="succeeded">Whether the child succeeded.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Wake trigger decision, deterministic wake message ID (when winner), and updated barrier state.</returns>
    public async Task<(bool ShouldEmitWake, string? WakeMessageId, NatsBarrierState State)> RecordChildCompletionAsync(
        string groupId,
        string childId,
        bool succeeded,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childId);

        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = BarrierKey(groupId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (NatsBarrierState? current, ulong revision) = await ReadBarrierEntryAsync(store, key, ct)
                .ConfigureAwait(false);
            if (current is null)
            {
                throw new KeyNotFoundException($"Barrier '{groupId}' was not found.");
            }

            if (!current.ChildIds.Contains(childId, StringComparer.Ordinal))
            {
                throw new ArgumentException($"Child '{childId}' is not registered in barrier '{groupId}'.", nameof(childId));
            }

            if (HasChildCompleted(current, childId))
            {
                return (false, null, current);
            }

            (NatsBarrierState updated, bool triggersWake) = ComputeNextState(current, childId, succeeded, _timeProvider.GetUtcNow());
            byte[] payload = _serializer.Serialize(updated).ToArray();

            if (await TryUpdateBarrierAsync(store, key, payload, revision, ct).ConfigureAwait(false))
            {
                return (triggersWake, triggersWake ? BarrierWakeMessageId(groupId) : null, updated);
            }
        }

        throw new InvalidOperationException($"Failed to update barrier '{groupId}' after {MaxCasAttempts} CAS attempts.");
    }

    private static (NatsBarrierState Updated, bool TriggersWake) ComputeNextState(
        NatsBarrierState current,
        string childId,
        bool succeeded,
        DateTimeOffset now)
    {
        List<string> succeededIds = [.. current.SucceededChildIds];
        List<string> failedIds = [.. current.FailedChildIds];
        if (succeeded)
        {
            succeededIds.Add(childId);
        }
        else
        {
            failedIds.Add(childId);
        }

        int succeededCount = succeededIds.Count;
        int completedCount = succeededCount + failedIds.Count;
        int remainingCount = Math.Max(0, current.TotalCount - completedCount);
        bool isAll = string.Equals(current.JoinPolicy, "all", StringComparison.Ordinal);

        bool reachedTarget = isAll ? completedCount >= current.TotalCount : succeededCount >= current.RequiredCount;
        bool quorumUnreachable = !isAll && (succeededCount + remainingCount) < current.RequiredCount;
        bool triggersWake = !current.WakeEmitted && (reachedTarget || quorumUnreachable);
        bool isEarlyUnreachable = triggersWake && quorumUnreachable && !reachedTarget;

        NatsBarrierState updated = current with
        {
            SucceededChildIds = succeededIds,
            FailedChildIds = failedIds,
            WakeEmitted = current.WakeEmitted || triggersWake,
            IsEarlyUnreachableWake = current.IsEarlyUnreachableWake || isEarlyUnreachable,
            TriggeredAtUtc = triggersWake ? now : current.TriggeredAtUtc,
        };

        return (updated, triggersWake);
    }

    private static bool HasChildCompleted(NatsBarrierState state, string childId) =>
        state.SucceededChildIds.Contains(childId, StringComparer.Ordinal)
        || state.FailedChildIds.Contains(childId, StringComparer.Ordinal);

    private static async Task<bool> TryUpdateBarrierAsync(
        INatsKVStore store,
        string key,
        byte[] payload,
        ulong expectedRevision,
        CancellationToken ct)
    {
        try
        {
            _ = await store.UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (NatsKVWrongLastRevisionException)
        {
            return false;
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            return false;
        }
    }

    private async Task<(NatsBarrierState? State, ulong Revision)> ReadBarrierEntryAsync(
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
            return (null, 0);
        }

        NatsBarrierState state = _serializer.Deserialize<NatsBarrierState>(bytes);
        return (state, entry.Value.Revision);
    }

    private async Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct)
    {
        if (_metaStore is not null)
        {
            return _metaStore;
        }

        _metaStore = await _provisioner.KeyValue.GetStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        return _metaStore;
    }

    private static List<string> ValidateUniqueChildIds(IReadOnlyList<string> childIds)
    {
        if (childIds.Count == 0)
        {
            throw new ArgumentException("At least one child ID must be registered on a barrier.", nameof(childIds));
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> result = new(childIds.Count);
        foreach (string childId in childIds)
        {
            if (string.IsNullOrWhiteSpace(childId))
            {
                throw new ArgumentException("Child IDs cannot be null or whitespace.", nameof(childIds));
            }

            if (!seen.Add(childId))
            {
                throw new ArgumentException($"Duplicate child ID '{childId}' in barrier specification.", nameof(childIds));
            }

            result.Add(childId);
        }

        return result;
    }

    private static (string Policy, int RequiredCount) ValidateJoinPolicy(string joinPolicy, int? quorum, int childCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(joinPolicy);
        string normalized = joinPolicy.Trim().ToLowerInvariant();
        if (string.Equals(normalized, "all", StringComparison.Ordinal))
        {
            return ("all", childCount);
        }

        if (string.Equals(normalized, "quorum", StringComparison.Ordinal))
        {
            if (!quorum.HasValue)
            {
                throw new ArgumentException("Quorum value is required when joinPolicy is 'quorum'.", nameof(quorum));
            }

            if (quorum.Value < 1 || quorum.Value > childCount)
            {
                throw new ArgumentOutOfRangeException(nameof(quorum), quorum.Value, "Quorum must be between 1 and childIds.Count.");
            }

            return ("quorum", quorum.Value);
        }

        throw new ArgumentException($"Unsupported join policy '{joinPolicy}'. Expected 'all' or 'quorum'.", nameof(joinPolicy));
    }
}
