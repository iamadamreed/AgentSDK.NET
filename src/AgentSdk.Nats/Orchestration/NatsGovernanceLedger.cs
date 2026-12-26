using System.Buffers;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue.Governance;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Distributed <see cref="IGovernanceLedger"/> persisted in <c>&lt;P&gt;_META</c> at
/// <c>gov.run.&lt;rootRunId&gt;</c> using optimistic revision CAS updates and broadcasting
/// subtree cancellations on <c>ag.run.cancel.&lt;sid&gt;</c>.
/// </summary>
public sealed class NatsGovernanceLedger : IGovernanceLedger
{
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
        (GovernanceRunState? state, ulong rev, bool found) = await NatsKvCasHelper
            .TryReadEntryAsync<GovernanceRunState>(meta, LedgerKey(rootRunId), _serializer, ct)
            .ConfigureAwait(false);
        return found && state is not null ? state with { Revision = rev } : null;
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

        (bool saved, GovernanceRunState? state, ulong rev) = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                key,
                _serializer,
                MaxCasAttempts,
                (existing, _) => existing is not null
                    ? null
                    : new GovernanceRunState
                    {
                        RootRunId = rootRunId,
                        RemainingBudgetUsd = initialBudgetUsd,
                        MaxDepth = maxDepth,
                        MaxFanOut = maxFanOut,
                        Revision = 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    },
                ct)
            .ConfigureAwait(false);

        if (saved && state is not null)
        {
            return state with { Revision = rev };
        }

        if (state is not null)
        {
            return state with { Revision = rev };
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
        GovernanceDecision? denial = null;

        (bool saved, _, _) = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                key,
                _serializer,
                MaxCasAttempts,
                (state, rev) =>
                {
                    denial = ValidateSpawnReservation(rootRunId, state, parentSessionId, currentDepth, requestedBudgetUsd);
                    if (denial is not null)
                    {
                        return null;
                    }

                    GovernanceRunState current = state!;
                    int active = current.ActiveChildrenByParent.GetValueOrDefault(parentSessionId.Value);
                    Dictionary<string, int> updatedChildren = new(current.ActiveChildrenByParent, StringComparer.Ordinal)
                    {
                        [parentSessionId.Value] = active + 1,
                    };
                    return current with
                    {
                        RemainingBudgetUsd = current.RemainingBudgetUsd - requestedBudgetUsd,
                        ActiveChildrenByParent = updatedChildren,
                        Revision = rev + 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    };
                },
                ct)
            .ConfigureAwait(false);

        if (denial is not null)
        {
            return denial;
        }

        return saved
            ? GovernanceDecision.Permit
            : GovernanceDecision.Deny($"CAS contention exhausted while reserving spawn for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task ReleaseChildAsync(RunId rootRunId, SessionId parentSessionId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        _ = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                LedgerKey(rootRunId),
                _serializer,
                MaxCasAttempts,
                (state, rev) =>
                {
                    if (state is null
                        || !state.ActiveChildrenByParent.TryGetValue(parentSessionId.Value, out int active)
                        || active <= 0)
                    {
                        return null;
                    }

                    Dictionary<string, int> updated = new(state.ActiveChildrenByParent, StringComparer.Ordinal)
                    {
                        [parentSessionId.Value] = active - 1,
                    };
                    return state with
                    {
                        ActiveChildrenByParent = updated,
                        Revision = rev + 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    };
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> IncrementHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        int nextHop = 0;

        (bool saved, _, _) = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                LedgerKey(rootRunId),
                _serializer,
                MaxCasAttempts,
                (state, rev) =>
                {
                    GovernanceRunState current = state ?? CreateEmptyState(rootRunId);
                    nextHop = current.HopCountBySession.GetValueOrDefault(sessionId.Value) + 1;
                    Dictionary<string, int> updated = new(current.HopCountBySession, StringComparer.Ordinal)
                    {
                        [sessionId.Value] = nextHop,
                    };
                    return current with
                    {
                        HopCountBySession = updated,
                        Revision = rev + 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    };
                },
                ct)
            .ConfigureAwait(false);

        return saved
            ? nextHop
            : throw new InvalidOperationException($"CAS contention exhausted while incrementing hop count for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task ResetHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        _ = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                LedgerKey(rootRunId),
                _serializer,
                MaxCasAttempts,
                (state, rev) =>
                {
                    if (state is null)
                    {
                        return null;
                    }

                    Dictionary<string, int> updated = new(state.HopCountBySession, StringComparer.Ordinal)
                    {
                        [sessionId.Value] = 0,
                    };
                    return state with
                    {
                        HopCountBySession = updated,
                        Revision = rev + 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    };
                },
                ct)
            .ConfigureAwait(false);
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
        int nextTurns = 0;

        (bool saved, _, _) = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                LedgerKey(rootRunId),
                _serializer,
                MaxCasAttempts,
                (state, rev) =>
                {
                    GovernanceRunState current = state ?? CreateEmptyState(rootRunId);
                    nextTurns = checked(current.SpentTurns + deltaTurns);
                    return current with
                    {
                        SpentTurns = nextTurns,
                        Revision = rev + 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    };
                },
                ct)
            .ConfigureAwait(false);

        return saved
            ? nextTurns
            : throw new InvalidOperationException($"CAS contention exhausted while updating spent turns for run '{rootRunId.Value}'.");
    }

    /// <inheritdoc />
    public async Task CancelRunAsync(RunId rootRunId, string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        (bool saved, GovernanceRunState? finalState, _) = await NatsKvCasHelper
            .UpdateCasAsync<GovernanceRunState>(
                meta,
                LedgerKey(rootRunId),
                _serializer,
                MaxCasAttempts,
                (state, rev) =>
                {
                    GovernanceRunState current = state ?? CreateEmptyState(rootRunId);
                    return current with
                    {
                        IsCancelled = true,
                        CancelReason = reason,
                        Revision = rev + 1,
                        UpdatedAtUtc = _timeProvider.GetUtcNow(),
                    };
                },
                ct)
            .ConfigureAwait(false);

        if (!saved || finalState is null)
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
        ReadOnlyMemory<byte> payload = EncodeCancelPayload(rootRunId, sessionId.Value, reason, _timeProvider.GetUtcNow());
        await _connection
            .PublishAsync(_subjects.RunCancelSubject(sessionId), payload, serializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default, cancellationToken: ct)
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
            ReadOnlyMemory<byte> payload = EncodeCancelPayload(rootRunId, target, reason, now);
            await _connection
                .PublishAsync(
                    _subjects.RunCancelSubject(new SessionId(target)),
                    payload,
                    serializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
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

    private Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct) =>
        _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct);

    private static string LedgerKey(RunId rootRunId) =>
        $"gov.run.{SubjectRegistry.SanitizeToken(rootRunId.Value)}";

    private static ReadOnlyMemory<byte> EncodeCancelPayload(
        RunId rootRunId,
        string sessionId,
        string reason,
        DateTimeOffset cancelledAtUtc)
    {
        ArrayBufferWriter<byte> buffer = new(128);
        using Utf8JsonWriter writer = new(buffer);
        writer.WriteStartObject();
        writer.WriteString("rootRunId"u8, rootRunId.Value);
        writer.WriteString("sessionId"u8, sessionId);
        writer.WriteString("reason"u8, reason);
        writer.WriteString("cancelledAtUtc"u8, cancelledAtUtc);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenMemory;
    }
}
