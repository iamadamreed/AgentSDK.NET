using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.BehaviorTree;
using AgentSdk.Nats.Fabric;
using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Convenience Behavior Tree run coordinator compiling <see cref="BehaviorTreeDefinition"/> genomes
/// via <see cref="IBehaviorTreeEngine"/> and delegating durable event-sourced execution to
/// <see cref="NatsRunCoordinator{TState, TInput}"/>.
/// </summary>
public sealed class NatsBehaviorTreeRunCoordinator
{
    private const int DefaultMaxOccAttempts = 8;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly IBehaviorTreeEngine _engine;
    private readonly IWorkQueue? _workQueue;
    private readonly TimeProvider _timeProvider;
    private readonly int _snapshotEveryNEvents;
    private readonly NatsRunCoordinatorOptions? _options;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsBehaviorTreeRunCoordinator"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning JetStream and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for run-input and snapshot envelopes.</param>
    /// <param name="engine">Optional Behavior Tree engine; defaults to <see cref="BehaviorTreeEngine"/>.</param>
    /// <param name="workQueue">Optional work queue used to enqueue deterministic effect work items.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="snapshotEveryNEvents">
    /// Optional automatic checkpoint cadence measured in replayed inputs since the last snapshot (<c>0</c> disables auto-snapshotting).
    /// </param>
    /// <param name="options">Optional enrichment and warm-affinity settings applied when building effect work items.</param>
    public NatsBehaviorTreeRunCoordinator(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        IBehaviorTreeEngine? engine = null,
        IWorkQueue? workQueue = null,
        TimeProvider? timeProvider = null,
        int snapshotEveryNEvents = 0,
        NatsRunCoordinatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshotEveryNEvents);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _engine = engine ?? new BehaviorTreeEngine();
        _workQueue = workQueue;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshotEveryNEvents = snapshotEveryNEvents;
        _options = options;
    }

    /// <summary>
    /// Folds the optional checkpoint and all subsequent <c>&lt;P&gt;_RUN_IN</c> entries for <paramref name="runId"/>
    /// against <paramref name="definition"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Behavior Tree definition used to evaluate replayed inputs.</param>
    /// <param name="initialBudgetUsd">Initial USD budget when starting from an empty log.</param>
    /// <param name="initialVariables">Optional initial context variables when starting from an empty log.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The folded state, last folded subject sequence, and count of inputs replayed after the checkpoint.</returns>
    public Task<(BehaviorState State, ulong LastSequence, int EventsReplayed)> FoldAsync(
        RunId runId,
        BehaviorTreeDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null,
        CancellationToken ct = default) =>
        ForDefinition(definition).FoldAsync(runId, initialBudgetUsd, initialVariables, ct);

    /// <summary>
    /// Appends a single <see cref="BehaviorInput"/> to <c>&lt;P&gt;_RUN_IN</c> using
    /// <c>ExpectedLastSubjectSequence</c> OCC and lost-ack recovery via <c>Nats-Msg-Id</c>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Behavior Tree definition owning this run.</param>
    /// <param name="input">Input cue to append.</param>
    /// <param name="expectedLastSubjectSequence">Expected last stream sequence on the run subject.</param>
    /// <param name="inputId">Optional caller-supplied idempotency identifier for lost-ack recovery.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stream sequence assigned to the appended (or recovered) input.</returns>
    public Task<ulong> AppendInputAsync(
        RunId runId,
        BehaviorTreeDefinition definition,
        BehaviorInput input,
        ulong? expectedLastSubjectSequence = null,
        string? inputId = null,
        CancellationToken ct = default) =>
        ForDefinition(definition).AppendInputAsync(runId, input, expectedLastSubjectSequence, inputId, ct);

    /// <summary>
    /// Atomically folds the run state, validates <paramref name="input"/> against <paramref name="definition"/>,
    /// appends it with OCC retries, emits deterministic effect work items, and optionally saves a checkpoint.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Behavior Tree definition.</param>
    /// <param name="input">Input cue to apply.</param>
    /// <param name="initialBudgetUsd">Initial USD budget if the run has no events yet.</param>
    /// <param name="initialVariables">Optional initial variables if the run has no events yet.</param>
    /// <param name="inputId">Optional idempotency identifier enabling lost-ack recovery across retries.</param>
    /// <param name="maxAttempts">Maximum OCC retry attempts before throwing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// A tuple containing the assigned sequence, resulting state, deterministic effect work items,
    /// rejection flag, and optional rejection reason.
    /// </returns>
    public Task<(ulong Sequence, BehaviorState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)>
        StepAndAppendAsync(
            RunId runId,
            BehaviorTreeDefinition definition,
            BehaviorInput input,
            decimal initialBudgetUsd = 0m,
            IReadOnlyDictionary<string, string>? initialVariables = null,
            string? inputId = null,
            int maxAttempts = DefaultMaxOccAttempts,
            CancellationToken ct = default) =>
        ForDefinition(definition).StepAndAppendAsync(
            runId,
            input,
            initialBudgetUsd,
            initialVariables,
            inputId,
            maxAttempts,
            ct);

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
    /// Persists a monotonic checkpoint <c>run.snap.&lt;runId&gt;</c> in <c>&lt;P&gt;_META</c> tagged with the definition hash.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Behavior Tree definition owning this snapshot.</param>
    /// <param name="lastFoldedSequence">Last stream sequence incorporated into <paramref name="state"/>.</param>
    /// <param name="state">Behavior Tree state snapshot to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if persisted; <see langword="false"/> if a newer checkpoint already exists.</returns>
    public Task<bool> SaveSnapshotAsync(
        RunId runId,
        BehaviorTreeDefinition definition,
        ulong lastFoldedSequence,
        BehaviorState state,
        CancellationToken ct = default) =>
        ForDefinition(definition).SaveSnapshotAsync(runId, lastFoldedSequence, state, ct);

    /// <summary>
    /// Persists a monotonic checkpoint <c>run.snap.&lt;runId&gt;</c> in <c>&lt;P&gt;_META</c> without a flow hash.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="lastFoldedSequence">Last stream sequence incorporated into <paramref name="state"/>.</param>
    /// <param name="state">Behavior Tree state snapshot to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if persisted; <see langword="false"/> if a newer checkpoint already exists.</returns>
    public Task<bool> SaveSnapshotAsync(
        RunId runId,
        ulong lastFoldedSequence,
        BehaviorState state,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        return NatsRunStorage.SaveSnapshotAsync(
            _provisioner,
            _subjects,
            _serializer,
            _timeProvider,
            runId,
            lastFoldedSequence,
            flowHash: null,
            BehaviorJsonSerializer.SerializeState(state),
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
    public static string BuildEffectIdempotencyKey(RunId runId, ulong sequence, int index) =>
        NatsRunStorage.BuildEffectIdempotencyKey(runId, sequence, index);

    private NatsRunCoordinator<BehaviorState, BehaviorInput> ForDefinition(BehaviorTreeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        IBehaviorFlow flow = _engine.Compile(definition);
        return new NatsRunCoordinator<BehaviorState, BehaviorInput>(
            _provisioner,
            _subjects,
            _serializer,
            flow,
            _workQueue,
            _timeProvider,
            _snapshotEveryNEvents,
            _options);
    }
}
