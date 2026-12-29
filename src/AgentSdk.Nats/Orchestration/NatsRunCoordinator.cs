using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.BehaviorTree;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Leaderless event-sourced coordinator folding <c>&lt;P&gt;_RUN_IN</c> using any
/// <see cref="IRunReducer{TState, TInput}"/>, optional <c>run.snap.&lt;runId&gt;</c> checkpoints in
/// <c>&lt;P&gt;_META</c>, optimistic concurrency via <c>ExpectedLastSubjectSequence</c> with lost-ack recovery,
/// and deterministic effect emission deduplicated via <c>Nats-Msg-Id</c>.
/// </summary>
/// <typeparam name="TState">Immutable runtime state type.</typeparam>
/// <typeparam name="TInput">Input event type.</typeparam>
public sealed class NatsRunCoordinator<TState, TInput>
{
    private const int DefaultMaxOccAttempts = 8;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly IRunReducer<TState, TInput> _reducer;
    private readonly IWorkQueue? _workQueue;
    private readonly TimeProvider _timeProvider;
    private readonly int _snapshotEveryNEvents;
    private readonly NatsRunCoordinatorOptions? _options;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsRunCoordinator{TState, TInput}"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning JetStream and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for run-input and snapshot envelopes.</param>
    /// <param name="reducer">Pure deterministic reducer defining start, step, and JSON codecs.</param>
    /// <param name="workQueue">Optional work queue used to enqueue deterministic effect work items.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="snapshotEveryNEvents">
    /// Optional automatic checkpoint cadence measured in replayed inputs since the last snapshot (<c>0</c> disables auto-snapshotting).
    /// </param>
    /// <param name="options">Optional enrichment and warm-affinity settings applied when building effect work items.</param>
    public NatsRunCoordinator(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        IRunReducer<TState, TInput> reducer,
        IWorkQueue? workQueue = null,
        TimeProvider? timeProvider = null,
        int snapshotEveryNEvents = 0,
        NatsRunCoordinatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(reducer);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshotEveryNEvents);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _reducer = reducer;
        _workQueue = workQueue;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshotEveryNEvents = snapshotEveryNEvents;
        _options = options;
    }

    /// <summary>
    /// Folds the optional checkpoint <c>run.snap.&lt;runId&gt;</c> and all subsequent <c>&lt;P&gt;_RUN_IN</c>
    /// entries for <paramref name="runId"/> into the current immutable <typeparamref name="TState"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="initialBudgetUsd">Initial USD budget when starting from an empty log.</param>
    /// <param name="initialVariables">Optional initial context variables when starting from an empty log.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The folded state, last folded subject sequence, and count of inputs replayed after the checkpoint.</returns>
    public async Task<(TState State, ulong LastSequence, int EventsReplayed)> FoldAsync(
        RunId runId,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null,
        CancellationToken ct = default)
    {
        NatsRunSnapshotRecord? snapshot = await TryLoadSnapshotAsync(runId, ct).ConfigureAwait(false);
        TState state = snapshot is not null
            ? _reducer.DeserializeState(NatsRunStorage.DecodeSnapshotState(snapshot))
            : _reducer.Start(initialBudgetUsd, initialVariables).State;
        ulong afterSeq = snapshot?.LastFoldedSequence ?? 0;

        IReadOnlyList<(ulong Sequence, NatsRunInputEnvelope Envelope)> tail =
            await ReadInputsAsync(runId, afterSeq, ct).ConfigureAwait(false);

        ulong lastSeq = afterSeq;
        int replayed = 0;
        foreach ((ulong seq, NatsRunInputEnvelope envelope) in tail)
        {
            TInput input = _reducer.DeserializeInput(envelope.InputJson);
            BehaviorStepResult<TState> step = _reducer.Step(state, input);
            if (!step.WasRejected)
            {
                state = step.NextState;
            }

            lastSeq = seq;
            replayed++;
        }

        return (state, lastSeq, replayed);
    }

    /// <summary>
    /// Appends a single <typeparamref name="TInput"/> to <c>&lt;P&gt;_RUN_IN</c> using
    /// <c>ExpectedLastSubjectSequence</c> OCC and deterministic lost-ack recovery via <c>Nats-Msg-Id</c>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="input">Input event to append.</param>
    /// <param name="expectedLastSubjectSequence">Expected last stream sequence on the run subject.</param>
    /// <param name="inputId">Optional caller-supplied idempotency identifier for lost-ack recovery.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stream sequence assigned to the appended (or recovered) input.</returns>
    public async Task<ulong> AppendInputAsync(
        RunId runId,
        TInput input,
        ulong? expectedLastSubjectSequence = null,
        string? inputId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        string resolvedInputId = string.IsNullOrWhiteSpace(inputId) ? Guid.NewGuid().ToString("N") : inputId.Trim();
        string msgId = NatsRunStorage.BuildInputMessageId(runId, resolvedInputId);
        string subject = _subjects.RunInputSubject(runId);

        NatsRunInputEnvelope envelope = new()
        {
            RunId = runId.Value,
            InputId = resolvedInputId,
            DefinitionId = _reducer.FlowId,
            DefinitionVersion = _reducer.FlowVersion,
            InputJson = _reducer.SerializeInput(input),
            SubmittedAtUtc = _timeProvider.GetUtcNow(),
        };

        ReadOnlyMemory<byte> payload = _serializer.Serialize(envelope);
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);
        NatsJSPubOpts opts = new()
        {
            MsgId = msgId,
            ExpectedLastSubjectSequence = expectedLastSubjectSequence,
        };

        return await NatsRunStorage
            .PublishWithLostAckRecoveryAsync(_provisioner, _subjects, runId, subject, payload, opts, headers, msgId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically folds the run state, validates <paramref name="input"/> via <see cref="IRunReducer{TState, TInput}.Step"/>,
    /// appends it with <c>ExpectedLastSubjectSequence</c> OCC (retrying on concurrent writers),
    /// emits deterministic effect work items with <c>IdempotencyKey = fx-&lt;runId&gt;-&lt;seq&gt;-&lt;i&gt;</c>,
    /// and optionally saves a <c>run.snap.&lt;runId&gt;</c> checkpoint.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="input">Input event to apply.</param>
    /// <param name="initialBudgetUsd">Initial USD budget if the run has no events yet.</param>
    /// <param name="initialVariables">Optional initial variables if the run has no events yet.</param>
    /// <param name="inputId">Optional idempotency identifier enabling lost-ack recovery across retries.</param>
    /// <param name="maxAttempts">Maximum OCC retry attempts before throwing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// A tuple containing the assigned sequence, resulting state, deterministic effect work items,
    /// rejection flag, and optional rejection reason.
    /// </returns>
    public async Task<(ulong Sequence, TState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)>
        StepAndAppendAsync(
            RunId runId,
            TInput input,
            decimal initialBudgetUsd = 0m,
            IReadOnlyDictionary<string, string>? initialVariables = null,
            string? inputId = null,
            int maxAttempts = DefaultMaxOccAttempts,
            CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        string resolvedInputId = string.IsNullOrWhiteSpace(inputId) ? Guid.NewGuid().ToString("N") : inputId.Trim();
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            (TState state, ulong lastSeq, int replayed) = await FoldAsync(
                runId,
                initialBudgetUsd,
                initialVariables,
                ct).ConfigureAwait(false);

            BehaviorStepResult<TState> result = _reducer.Step(state, input);
            if (result.WasRejected)
            {
                return (lastSeq, state, [], true, result.RejectionReason);
            }

            ulong? appendedSeq = await TryAppendOrRecoverAsync(
                runId,
                input,
                lastSeq,
                resolvedInputId,
                ct).ConfigureAwait(false);
            if (appendedSeq is not { } seq)
            {
                continue;
            }

            IReadOnlyList<WorkItem> effectItems = await NatsRunStorage
                .BuildAndEnrichEffectWorkItemsAsync(
                    _provisioner,
                    _subjects,
                    _serializer,
                    _timeProvider,
                    _options,
                    runId,
                    seq,
                    result.Effects,
                    ct)
                .ConfigureAwait(false);
            await EnqueueEffectsAsync(effectItems, ct).ConfigureAwait(false);

            if (_snapshotEveryNEvents > 0 && replayed + 1 >= _snapshotEveryNEvents)
            {
                await SaveSnapshotAsync(runId, seq, result.NextState, ct).ConfigureAwait(false);
            }

            return (seq, result.NextState, effectItems, false, null);
        }

        throw new InvalidOperationException(
            $"OCC retries ({maxAttempts}) exhausted while appending input for run '{runId.Value}'.");
    }

    /// <summary>
    /// Reads all <c>&lt;P&gt;_RUN_IN</c> input envelopes for <paramref name="runId"/> strictly after <paramref name="afterSequence"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="afterSequence">Exclusive lower bound stream sequence.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of stream sequence and input envelope pairs.</returns>
    public Task<IReadOnlyList<(ulong Sequence, NatsRunInputEnvelope Envelope)>> ReadInputsAsync(
        RunId runId,
        ulong afterSequence = 0,
        CancellationToken ct = default) =>
        NatsRunStorage.ReadInputsAsync(_provisioner, _subjects, _serializer, runId, afterSequence, ct);

    /// <summary>
    /// Loads the latest checkpoint <c>run.snap.&lt;runId&gt;</c> from <c>&lt;P&gt;_META</c>, if present.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The checkpoint record, or <see langword="null"/> when absent.</returns>
    public Task<NatsRunSnapshotRecord?> TryLoadSnapshotAsync(
        RunId runId,
        CancellationToken ct = default) =>
        NatsRunStorage.TryLoadSnapshotAsync(_provisioner, _subjects, _serializer, runId, ct);

    /// <summary>
    /// Persists a monotonic checkpoint <c>run.snap.&lt;runId&gt;</c> in <c>&lt;P&gt;_META</c> using CAS
    /// so stale checkpoints never overwrite a newer sequence.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="lastFoldedSequence">Last stream sequence incorporated into <paramref name="state"/>.</param>
    /// <param name="state">State snapshot to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if this checkpoint was persisted; <see langword="false"/> if a newer checkpoint already exists.</returns>
    public Task<bool> SaveSnapshotAsync(
        RunId runId,
        ulong lastFoldedSequence,
        TState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        string stateJson = _reducer.SerializeState(state);
        return NatsRunStorage.SaveSnapshotAsync(
            _provisioner,
            _subjects,
            _serializer,
            _timeProvider,
            runId,
            lastFoldedSequence,
            _reducer.FlowHash,
            stateJson,
            ct);
    }

    /// <summary>
    /// Records active session ownership for <paramref name="nodeId"/> within <paramref name="runId"/>
    /// in <c>&lt;P&gt;_META</c>, fencing stale writes only when targeting the same session with a lower epoch.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="nodeId">Behavior Tree node identifier.</param>
    /// <param name="sessionId">Session identifier currently bound to the node.</param>
    /// <param name="ownerWorkerId">Worker identifier owning the session.</param>
    /// <param name="workerEpoch">Monotonic worker epoch for the session.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if recorded; <see langword="false"/> if fenced by a newer epoch on the same session.</returns>
    public Task<bool> RecordStepOwnershipAsync(
        RunId runId,
        string nodeId,
        SessionId sessionId,
        WorkerId ownerWorkerId,
        ulong workerEpoch = 0,
        CancellationToken ct = default) =>
        NatsRunStorage.RecordStepOwnershipAsync(
            _provisioner,
            _subjects,
            _serializer,
            _timeProvider,
            runId,
            nodeId,
            sessionId,
            ownerWorkerId,
            workerEpoch,
            ct);

    /// <summary>
    /// Loads the recorded session ownership for <paramref name="nodeId"/> within <paramref name="runId"/>, if present.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="nodeId">Behavior Tree node identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The ownership record, or <see langword="null"/> when absent.</returns>
    public Task<NatsRunStepOwnershipRecord?> TryGetStepOwnershipAsync(
        RunId runId,
        string nodeId,
        CancellationToken ct = default) =>
        NatsRunStorage.TryGetStepOwnershipAsync(_provisioner, _subjects, _serializer, runId, nodeId, ct);

    /// <summary>
    /// Clears any recorded session ownership for <paramref name="nodeId"/> within <paramref name="runId"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="nodeId">Behavior Tree node identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ClearStepOwnershipAsync(
        RunId runId,
        string nodeId,
        CancellationToken ct = default) =>
        NatsRunStorage.ClearStepOwnershipAsync(_provisioner, _subjects, runId, nodeId, ct);

    /// <summary>
    /// Maps pure emitted <see cref="BehaviorEffect"/> descriptors into deterministic <see cref="WorkItem"/> instances
    /// with <c>IdempotencyKey = $"fx-{runId}-{sequence}-{index}"</c>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="sequence">Stream sequence of the input that produced these effects.</param>
    /// <param name="effects">Emitted effects in step order.</param>
    /// <returns>Ordered list of deterministic effect work items.</returns>
    [SuppressMessage(
        "Design",
        "CA1000:Do not declare static members on generic types",
        Justification = "Matches the documented NatsRunCoordinator<TState, TInput> contract.")]
    public static IReadOnlyList<WorkItem> BuildEffectWorkItems(
        RunId runId,
        ulong sequence,
        IReadOnlyList<BehaviorEffect> effects) =>
        NatsRunStorage.BuildEffectWorkItems(runId, sequence, effects);

    /// <summary>
    /// Formats the deterministic idempotency key for an effect emitted at <paramref name="sequence"/> and <paramref name="index"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="sequence">Input stream sequence.</param>
    /// <param name="index">Zero-based effect index within the step.</param>
    /// <returns>Deterministic key <c>fx-&lt;runId&gt;-&lt;seq&gt;-&lt;i&gt;</c>.</returns>
    [SuppressMessage(
        "Design",
        "CA1000:Do not declare static members on generic types",
        Justification = "Matches the documented NatsRunCoordinator<TState, TInput> contract.")]
    public static string BuildEffectIdempotencyKey(RunId runId, ulong sequence, int index) =>
        NatsRunStorage.BuildEffectIdempotencyKey(runId, sequence, index);

    private async Task<ulong?> TryAppendOrRecoverAsync(
        RunId runId,
        TInput input,
        ulong expectedLastSubjectSequence,
        string inputId,
        CancellationToken ct)
    {
        try
        {
            return await AppendInputAsync(
                runId,
                input,
                expectedLastSubjectSequence,
                inputId,
                ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async Task EnqueueEffectsAsync(IReadOnlyList<WorkItem> items, CancellationToken ct)
    {
        if (_workQueue is null || items.Count == 0)
        {
            return;
        }

        foreach (WorkItem item in items)
        {
            _ = await _workQueue.EnqueueAsync(item, ct).ConfigureAwait(false);
        }
    }
}
