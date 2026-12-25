using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue.Governance;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Distributed <see cref="IGovernanceLedger"/> persisted in <c>&lt;P&gt;_META</c> at
/// <c>gov.run.&lt;rootRunId&gt;</c> using optimistic revision CAS updates and broadcasting
/// subtree cancellations on <c>ag.run.cancel.&lt;sid&gt;</c>.
/// </summary>
public sealed class NatsGovernanceLedger : IGovernanceLedger
{
    private const int WrongLastSequenceErrCode = 10071;
    private const int MaxCasAttempts = 24;

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly NatsSessionRegistry? _sessionRegistry;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsGovernanceLedger"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection used to broadcast cancel kill-switches.</param>
    /// <param name="provisioner">Fabric provisioner owning KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for <see cref="GovernanceRunState"/>.</param>
    /// <param name="sessionRegistry">Optional session registry queried to discover descendant sessions during cancellation.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public NatsGovernanceLedger(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        NatsSessionRegistry? sessionRegistry = null,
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
        _sessionRegistry = sessionRegistry;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<GovernanceRunState?> TryGetAsync(RunId rootRunId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        (GovernanceRunState? state, _) = await ReadEntryAsync(meta, LedgerKey(rootRunId), ct).ConfigureAwait(false);
        return state;
    }

    /// <inheritdoc />
    public async Task<GovernanceRunState> GetOrCreateAsync(
        RunId rootRunId,
        decimal initialBudgetUsd,
        int maxDepth = 3,
        int maxFanOut = 8,
        CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? existing, _) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            GovernanceRunState created = new()
            {
                RootRunId = rootRunId,
                RemainingBudgetUsd = initialBudgetUsd,
                MaxDepth = maxDepth,
                MaxFanOut = maxFanOut,
                Revision = 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, ulong rev) = await TrySaveCasAsync(meta, key, created, expectedRevision: 0, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                return created with { Revision = rev };
            }
        }

        throw new InvalidOperationException($"Failed to initialize governance ledger for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task<GovernanceDecision> TryReserveSpawnAsync(
        RunId rootRunId,
        SessionId parentSessionId,
        int currentDepth,
        decimal requestedBudgetUsd,
        CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? state, ulong rev) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            GovernanceDecision? denial = ValidateSpawnReservation(rootRunId, state, parentSessionId, currentDepth, requestedBudgetUsd);
            if (denial is not null)
            {
                return denial;
            }

            GovernanceRunState current = state!;
            int active = current.ActiveChildrenByParent.GetValueOrDefault(parentSessionId.Value);
            Dictionary<string, int> updatedChildren = new(current.ActiveChildrenByParent, StringComparer.Ordinal)
            {
                [parentSessionId.Value] = active + 1,
            };
            GovernanceRunState next = current with
            {
                RemainingBudgetUsd = current.RemainingBudgetUsd - requestedBudgetUsd,
                ActiveChildrenByParent = updatedChildren,
                Revision = rev + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, _) = await TrySaveCasAsync(meta, key, next, rev, ct).ConfigureAwait(false);
            if (saved)
            {
                return GovernanceDecision.Permit;
            }
        }

        return GovernanceDecision.Deny($"CAS contention exhausted while reserving spawn for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task ReleaseChildAsync(RunId rootRunId, SessionId parentSessionId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? state, ulong rev) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            if (state is null
                || !state.ActiveChildrenByParent.TryGetValue(parentSessionId.Value, out int active)
                || active <= 0)
            {
                return;
            }

            Dictionary<string, int> updated = new(state.ActiveChildrenByParent, StringComparer.Ordinal)
            {
                [parentSessionId.Value] = active - 1,
            };
            GovernanceRunState next = state with
            {
                ActiveChildrenByParent = updated,
                Revision = rev + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, _) = await TrySaveCasAsync(meta, key, next, rev, ct).ConfigureAwait(false);
            if (saved)
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> IncrementHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? state, ulong rev) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            GovernanceRunState current = state ?? CreateEmptyState(rootRunId);
            int nextHop = current.HopCountBySession.GetValueOrDefault(sessionId.Value) + 1;
            Dictionary<string, int> updated = new(current.HopCountBySession, StringComparer.Ordinal)
            {
                [sessionId.Value] = nextHop,
            };
            GovernanceRunState next = current with
            {
                HopCountBySession = updated,
                Revision = rev + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, _) = await TrySaveCasAsync(meta, key, next, rev, ct).ConfigureAwait(false);
            if (saved)
            {
                return nextHop;
            }
        }

        throw new InvalidOperationException($"CAS contention exhausted while incrementing hop count for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task ResetHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? state, ulong rev) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            if (state is null)
            {
                return;
            }

            Dictionary<string, int> updated = new(state.HopCountBySession, StringComparer.Ordinal)
            {
                [sessionId.Value] = 0,
            };
            GovernanceRunState next = state with
            {
                HopCountBySession = updated,
                Revision = rev + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, _) = await TrySaveCasAsync(meta, key, next, rev, ct).ConfigureAwait(false);
            if (saved)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Atomically increments <see cref="GovernanceRunState.SpentTurns"/> for <paramref name="rootRunId"/>.
    /// </summary>
    /// <param name="rootRunId">Root run identifier.</param>
    /// <param name="deltaTurns">Positive number of completed turns to charge.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated cumulative turn count.</returns>
    public async Task<int> AddSpentTurnsAsync(RunId rootRunId, int deltaTurns = 1, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(deltaTurns, 1);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? state, ulong rev) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            GovernanceRunState current = state ?? CreateEmptyState(rootRunId);
            int nextTurns = checked(current.SpentTurns + deltaTurns);
            GovernanceRunState next = current with
            {
                SpentTurns = nextTurns,
                Revision = rev + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, _) = await TrySaveCasAsync(meta, key, next, rev, ct).ConfigureAwait(false);
            if (saved)
            {
                return nextTurns;
            }
        }

        throw new InvalidOperationException($"CAS contention exhausted while updating spent turns for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task CancelRunAsync(RunId rootRunId, string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = LedgerKey(rootRunId);
        GovernanceRunState? finalState = null;

        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (GovernanceRunState? state, ulong rev) = await ReadEntryAsync(meta, key, ct).ConfigureAwait(false);
            GovernanceRunState current = state ?? CreateEmptyState(rootRunId);
            GovernanceRunState next = current with
            {
                IsCancelled = true,
                CancelReason = reason,
                Revision = rev + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
            };

            (bool saved, _) = await TrySaveCasAsync(meta, key, next, rev, ct).ConfigureAwait(false);
            if (saved)
            {
                finalState = next;
                break;
            }
        }

        if (finalState is null)
        {
            throw new InvalidOperationException($"CAS contention exhausted while cancelling run '{rootRunId.Value}'.");
        }

        await BroadcastCancelSubtreeAsync(rootRunId, finalState, reason, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Broadcasts a kill-switch cancellation signal directly to <c>_subjects.RunCancelSubject(sessionId)</c>.
    /// </summary>
    /// <param name="rootRunId">Root run identifier.</param>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="reason">Cancellation reason.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task BroadcastCancelSessionAsync(
        RunId rootRunId,
        SessionId sessionId,
        string reason,
        CancellationToken ct = default)
    {
        byte[] payload = EncodeCancelPayload(rootRunId, sessionId.Value, reason, _timeProvider.GetUtcNow());
        await _connection
            .PublishAsync(_subjects.RunCancelSubject(sessionId), payload, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: ct)
            .ConfigureAwait(false);
    }

    private async Task BroadcastCancelSubtreeAsync(
        RunId rootRunId,
        GovernanceRunState state,
        string reason,
        CancellationToken ct)
    {
        HashSet<string> targets = new(StringComparer.Ordinal) { rootRunId.Value };
        foreach (string parentId in state.ActiveChildrenByParent.Keys)
        {
            targets.Add(parentId);
        }

        foreach (string sessionId in state.HopCountBySession.Keys)
        {
            targets.Add(sessionId);
        }

        if (_sessionRegistry is not null)
        {
            IReadOnlyList<SessionSummary> sessions = await _sessionRegistry
                .ListAsync(new SessionFilter { RunId = rootRunId }, ct)
                .ConfigureAwait(false);
            foreach (SessionSummary summary in sessions)
            {
                targets.Add(summary.SessionId.Value);
            }
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (string target in targets)
        {
            byte[] payload = EncodeCancelPayload(rootRunId, target, reason, now);
            await _connection
                .PublishAsync(
                    _subjects.RunCancelSubject(new SessionId(target)),
                    payload,
                    serializer: NatsRawSerializer<byte[]>.Default,
                    cancellationToken: ct)
                .ConfigureAwait(false);
        }
    }

    private static GovernanceDecision? ValidateSpawnReservation(
        RunId rootRunId,
        GovernanceRunState? state,
        SessionId parentSessionId,
        int currentDepth,
        decimal requestedBudgetUsd)
    {
        if (state is null)
        {
            return GovernanceDecision.Deny($"Governance ledger not initialized for run '{rootRunId}'.");
        }

        if (state.IsCancelled)
        {
            return GovernanceDecision.Deny($"Run '{rootRunId}' is cancelled.");
        }

        if (currentDepth + 1 > state.MaxDepth)
        {
            return GovernanceDecision.Deny($"MaxDepth {state.MaxDepth} exceeded.");
        }

        int active = state.ActiveChildrenByParent.GetValueOrDefault(parentSessionId.Value);
        if (active + 1 > state.MaxFanOut)
        {
            return GovernanceDecision.Deny($"MaxFanOut {state.MaxFanOut} exceeded.");
        }

        if (requestedBudgetUsd < 0 || requestedBudgetUsd > state.RemainingBudgetUsd)
        {
            return GovernanceDecision.Deny("Insufficient remaining USD budget.");
        }

        return null;
    }

    private GovernanceRunState CreateEmptyState(RunId rootRunId) => new()
    {
        RootRunId = rootRunId,
        Revision = 0,
        UpdatedAtUtc = _timeProvider.GetUtcNow(),
    };

    private async Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);

    private async Task<(GovernanceRunState? State, ulong Revision)> ReadEntryAsync(
        INatsKVStore meta,
        string key,
        CancellationToken ct)
    {
        NatsResult<NatsKVEntry<byte[]>> entry = await meta
            .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return (null, 0);
        }

        GovernanceRunState state = _serializer.Deserialize<GovernanceRunState>(bytes);
        return (state with { Revision = entry.Value.Revision }, entry.Value.Revision);
    }

    private async Task<(bool Saved, ulong Revision)> TrySaveCasAsync(
        INatsKVStore meta,
        string key,
        GovernanceRunState state,
        ulong expectedRevision,
        CancellationToken ct)
    {
        byte[] payload = _serializer.Serialize(state).ToArray();
        try
        {
            ulong rev = expectedRevision == 0
                ? await meta.CreateAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false)
                : await meta.UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
            return (true, rev);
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

    private static string LedgerKey(RunId rootRunId) =>
        $"gov.run.{SubjectRegistry.SanitizeToken(rootRunId.Value)}";

    private static byte[] EncodeCancelPayload(
        RunId rootRunId,
        string sessionId,
        string reason,
        DateTimeOffset cancelledAtUtc)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("rootRunId"u8, rootRunId.Value);
            writer.WriteString("sessionId"u8, sessionId);
            writer.WriteString("reason"u8, reason);
            writer.WriteString("cancelledAtUtc"u8, cancelledAtUtc);
            writer.WriteEndObject();
            writer.Flush();
            return ms.ToArray();
        }
    }
}
