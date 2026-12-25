using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Statechart;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Leaderless event-sourced statechart coordinator folding <c>&lt;P&gt;_RUN_IN</c> using
/// <see cref="IStatechartEngine.Step"/>, optional <c>run.snap.&lt;runId&gt;</c> checkpoints in
/// <c>&lt;P&gt;_META</c>, optimistic concurrency via <c>ExpectedLastSubjectSequence</c> with lost-ack recovery,
/// and deterministic effect emission deduplicated via <c>Nats-Msg-Id</c>.
/// </summary>
public sealed class NatsStatechartRunCoordinator
{
    private const int WrongLastSequenceErrCode = 10071;
    private const int StreamNotFoundHttpCode = 404;
    private const int DefaultMaxOccAttempts = 8;
    private const int MaxSnapshotCasAttempts = 6;
    private const int MaxLostAckScanCount = 1024;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly IStatechartEngine _engine;
    private readonly IWorkQueue? _workQueue;
    private readonly TimeProvider _timeProvider;
    private readonly int _snapshotEveryNEvents;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsStatechartRunCoordinator"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning JetStream and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for run-input and snapshot envelopes.</param>
    /// <param name="engine">Optional statechart engine; defaults to <see cref="StatechartEngine"/>.</param>
    /// <param name="workQueue">Optional work queue used to enqueue deterministic effect work items.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="snapshotEveryNEvents">
    /// Optional automatic checkpoint cadence measured in replayed inputs since the last snapshot (<c>0</c> disables auto-snapshotting).
    /// </param>
    public NatsStatechartRunCoordinator(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        IStatechartEngine? engine = null,
        IWorkQueue? workQueue = null,
        TimeProvider? timeProvider = null,
        int snapshotEveryNEvents = 0)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshotEveryNEvents);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _engine = engine ?? new StatechartEngine();
        _workQueue = workQueue;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshotEveryNEvents = snapshotEveryNEvents;
    }

    /// <summary>
    /// Folds the optional checkpoint <c>run.snap.&lt;runId&gt;</c> and all subsequent <c>&lt;P&gt;_RUN_IN</c>
    /// entries for <paramref name="runId"/> into the current immutable <see cref="MachineState"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Statechart definition used to evaluate replayed inputs.</param>
    /// <param name="initialBudgetUsd">Initial USD budget when starting from an empty log.</param>
    /// <param name="initialVariables">Optional initial context variables when starting from an empty log.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The folded state, last folded subject sequence, and count of inputs replayed after the checkpoint.</returns>
    public async Task<(MachineState State, ulong LastSequence, int EventsReplayed)> FoldAsync(
        RunId runId,
        MachineDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);

        NatsStatechartSnapshotRecord? snapshot = await TryLoadSnapshotAsync(runId, ct).ConfigureAwait(false);
        MachineState state = snapshot is not null
            ? MachineJsonSerializer.DeserializeState(snapshot.StateJson)
            : _engine.CreateInitialState(definition, initialBudgetUsd, initialVariables);
        ulong afterSeq = snapshot?.LastFoldedSequence ?? 0;

        IReadOnlyList<(ulong Sequence, NatsRunInputEnvelope Envelope)> tail =
            await ReadInputsAsync(runId, afterSeq, ct).ConfigureAwait(false);

        ulong lastSeq = afterSeq;
        int replayed = 0;
        foreach ((ulong seq, NatsRunInputEnvelope envelope) in tail)
        {
            MachineInput input = MachineJsonSerializer.DeserializeInput(envelope.InputJson);
            MachineTransitionResult step = _engine.Step(definition, state, input);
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
    /// Appends a single <see cref="MachineInput"/> to <c>&lt;P&gt;_RUN_IN</c> using
    /// <c>ExpectedLastSubjectSequence</c> OCC and deterministic lost-ack recovery via <c>Nats-Msg-Id</c>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Statechart definition owning this run.</param>
    /// <param name="input">Input event to append.</param>
    /// <param name="expectedLastSubjectSequence">Expected last stream sequence on the run subject.</param>
    /// <param name="inputId">Optional caller-supplied idempotency identifier for lost-ack recovery.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stream sequence assigned to the appended (or recovered) input.</returns>
    public async Task<ulong> AppendInputAsync(
        RunId runId,
        MachineDefinition definition,
        MachineInput input,
        ulong? expectedLastSubjectSequence = null,
        string? inputId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(input);

        string resolvedInputId = string.IsNullOrWhiteSpace(inputId) ? Guid.NewGuid().ToString("N") : inputId.Trim();
        string msgId = BuildInputMessageId(runId, resolvedInputId);
        string subject = _subjects.RunInputSubject(runId);

        NatsRunInputEnvelope envelope = new()
        {
            RunId = runId.Value,
            InputId = resolvedInputId,
            DefinitionId = definition.Id,
            DefinitionVersion = definition.Version,
            InputJson = MachineJsonSerializer.SerializeInput(input),
            SubmittedAtUtc = _timeProvider.GetUtcNow(),
        };

        byte[] payload = _serializer.Serialize(envelope).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);
        NatsJSPubOpts opts = new()
        {
            MsgId = msgId,
            ExpectedLastSubjectSequence = expectedLastSubjectSequence,
        };

        return await PublishWithLostAckRecoveryAsync(runId, subject, payload, opts, headers, msgId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically folds the run state, validates <paramref name="input"/> via <see cref="IStatechartEngine.Step"/>,
    /// appends it with <c>ExpectedLastSubjectSequence</c> OCC (retrying on concurrent writers),
    /// emits deterministic effect work items with <c>IdempotencyKey = fx-&lt;runId&gt;-&lt;seq&gt;-&lt;i&gt;</c>,
    /// and optionally saves a <c>run.snap.&lt;runId&gt;</c> checkpoint.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="definition">Statechart definition.</param>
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
    public async Task<(ulong Sequence, MachineState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)>
        StepAndAppendAsync(
            RunId runId,
            MachineDefinition definition,
            MachineInput input,
            decimal initialBudgetUsd = 0m,
            IReadOnlyDictionary<string, string>? initialVariables = null,
            string? inputId = null,
            int maxAttempts = DefaultMaxOccAttempts,
            CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        string resolvedInputId = string.IsNullOrWhiteSpace(inputId) ? Guid.NewGuid().ToString("N") : inputId.Trim();
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            (MachineState state, ulong lastSeq, int replayed) = await FoldAsync(
                runId,
                definition,
                initialBudgetUsd,
                initialVariables,
                ct).ConfigureAwait(false);

            MachineTransitionResult result = _engine.Step(definition, state, input);
            if (result.WasRejected)
            {
                return (lastSeq, state, [], true, result.RejectionReason);
            }

            ulong? appendedSeq = await TryAppendOrRecoverAsync(
                runId,
                definition,
                input,
                lastSeq,
                resolvedInputId,
                ct).ConfigureAwait(false);
            if (appendedSeq is not { } seq)
            {
                continue;
            }

            IReadOnlyList<WorkItem> effectItems = BuildEffectWorkItems(runId, seq, result.Effects);
            await EnqueueEffectsAsync(effectItems, ct).ConfigureAwait(false);

            if (_snapshotEveryNEvents > 0 && replayed + 1 >= _snapshotEveryNEvents)
            {
                await SaveSnapshotAsync(runId, seq, result.NextState, ct).ConfigureAwait(false);
            }

            return (seq, result.NextState, effectItems, false, null);
        }

        throw new InvalidOperationException(
            $"OCC retries ({maxAttempts}) exhausted while appending input '{input.EventName}' for run '{runId.Value}'.");
    }

    /// <summary>
    /// Reads all <c>&lt;P&gt;_RUN_IN</c> input envelopes for <paramref name="runId"/> strictly after <paramref name="afterSequence"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="afterSequence">Exclusive lower bound stream sequence.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of stream sequence and input envelope pairs.</returns>
    public async Task<IReadOnlyList<(ulong Sequence, NatsRunInputEnvelope Envelope)>> ReadInputsAsync(
        RunId runId,
        ulong afterSequence = 0,
        CancellationToken ct = default)
    {
        INatsJSStream? stream = await TryGetRunInputStreamAsync(ct).ConfigureAwait(false);
        if (stream is null || stream.Info.State.LastSeq <= afterSequence)
        {
            return [];
        }

        string subject = _subjects.RunInputSubject(runId);
        ulong nextSeq = Math.Max(afterSequence + 1, Math.Max(1UL, stream.Info.State.FirstSeq));
        ulong lastSeq = stream.Info.State.LastSeq;
        List<(ulong Sequence, NatsRunInputEnvelope Envelope)> results = [];

        while (nextSeq <= lastSeq)
        {
            ct.ThrowIfCancellationRequested();
            NatsMsg<byte[]> msg = await stream.GetDirectAsync(
                new StreamMsgGetRequest { Seq = nextSeq, NextBySubj = subject },
                NatsRawSerializer<byte[]>.Default,
                ct).ConfigureAwait(false);

            if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is null)
            {
                break;
            }

            if (msg.Headers?.Code is >= 400)
            {
                throw new FabricUnavailableException(
                    $"DirectGet on '{_subjects.RunInputStream}' failed for run '{runId.Value}' at sequence {nextSeq}: " +
                    $"{msg.Headers.Code} {msg.Headers.MessageText}.");
            }

            ulong seq = TryReadSequenceHeader(msg.Headers) ?? nextSeq;
            NatsRunInputEnvelope envelope = _serializer.Deserialize<NatsRunInputEnvelope>(msg.Data);
            results.Add((seq, envelope));
            nextSeq = seq + 1;
        }

        return results;
    }

    /// <summary>
    /// Loads the latest checkpoint <c>run.snap.&lt;runId&gt;</c> from <c>&lt;P&gt;_META</c>, if present.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The checkpoint record, or <see langword="null"/> when absent.</returns>
    public async Task<NatsStatechartSnapshotRecord?> TryLoadSnapshotAsync(
        RunId runId,
        CancellationToken ct = default)
    {
        (NatsStatechartSnapshotRecord? record, _) = await TryLoadSnapshotEntryAsync(runId, ct).ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// Persists a monotonic checkpoint <c>run.snap.&lt;runId&gt;</c> in <c>&lt;P&gt;_META</c> using CAS
    /// so stale checkpoints never overwrite a newer sequence.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="lastFoldedSequence">Last stream sequence incorporated into <paramref name="state"/>.</param>
    /// <param name="state">Statechart snapshot to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if this checkpoint was persisted; <see langword="false"/> if a newer checkpoint already exists.</returns>
    public async Task<bool> SaveSnapshotAsync(
        RunId runId,
        ulong lastFoldedSequence,
        MachineState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        INatsKVStore meta = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        string key = SnapshotKey(runId);
        NatsStatechartSnapshotRecord record = new()
        {
            RunId = runId.Value,
            LastFoldedSequence = lastFoldedSequence,
            StateJson = MachineJsonSerializer.SerializeState(state),
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
        };
        byte[] payload = _serializer.Serialize(record).ToArray();

        for (int attempt = 0; attempt < MaxSnapshotCasAttempts; attempt++)
        {
            (NatsStatechartSnapshotRecord? existing, ulong rev) = await TryLoadSnapshotEntryAsync(runId, ct)
                .ConfigureAwait(false);
            if (existing is not null && existing.LastFoldedSequence >= lastFoldedSequence)
            {
                return false;
            }

            if (await TryPutSnapshotCasAsync(meta, key, payload, rev, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps pure emitted <see cref="MachineEffect"/> descriptors into deterministic <see cref="WorkItem"/> instances
    /// with <c>IdempotencyKey = $"fx-{runId}-{sequence}-{index}"</c>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="sequence">Stream sequence of the input that produced these effects.</param>
    /// <param name="effects">Emitted effects in transition order.</param>
    /// <returns>Ordered list of deterministic effect work items.</returns>
    public static IReadOnlyList<WorkItem> BuildEffectWorkItems(
        RunId runId,
        ulong sequence,
        IReadOnlyList<MachineEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);
        if (effects.Count == 0)
        {
            return [];
        }

        WorkItem[] items = new WorkItem[effects.Count];
        for (int i = 0; i < effects.Count; i++)
        {
            string key = BuildEffectIdempotencyKey(runId, sequence, i);
            (string payloadType, string payloadJson, WorkPriorityLane lane) = EncodeEffect(runId, sequence, i, effects[i]);
            items[i] = new WorkItem
            {
                Id = key,
                IdempotencyKey = key,
                RootRunId = runId,
                Lane = lane,
                RoutingMode = RoutingMode.CapabilityPool,
                PayloadType = payloadType,
                PayloadJson = payloadJson,
            };
        }

        return items;
    }

    /// <summary>
    /// Formats the deterministic idempotency key for an effect emitted at <paramref name="sequence"/> and <paramref name="index"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="sequence">Input stream sequence.</param>
    /// <param name="index">Zero-based effect index within the transition.</param>
    /// <returns>Deterministic key <c>fx-&lt;runId&gt;-&lt;seq&gt;-&lt;i&gt;</c>.</returns>
    public static string BuildEffectIdempotencyKey(RunId runId, ulong sequence, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"fx-{runId.Value}-{sequence}-{index}");

    private async Task<ulong?> TryAppendOrRecoverAsync(
        RunId runId,
        MachineDefinition definition,
        MachineInput input,
        ulong expectedLastSubjectSequence,
        string inputId,
        CancellationToken ct)
    {
        try
        {
            return await AppendInputAsync(
                runId,
                definition,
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

    private async Task<ulong> PublishWithLostAckRecoveryAsync(
        RunId runId,
        string subject,
        byte[] payload,
        NatsJSPubOpts opts,
        NatsHeaders headers,
        string msgId,
        CancellationToken ct)
    {
        try
        {
            PubAckResponse ack = await _provisioner.JetStream
                .PublishAsync(subject, payload, NatsRawSerializer<byte[]>.Default, opts, headers, ct)
                .ConfigureAwait(false);

            if (ack.Error is not null)
            {
                if (opts.ExpectedLastSubjectSequence.HasValue && IsWrongLastSequence(ack.Error.ErrCode, ack.Error.Description))
                {
                    return await RecoverLostAckOrThrowAsync(
                        runId,
                        subject,
                        opts.ExpectedLastSubjectSequence.Value,
                        msgId,
                        ack.Error.Description ?? "wrong last sequence",
                        ct).ConfigureAwait(false);
                }

                throw new FabricUnavailableException(
                    $"JetStream rejected run-input append for '{runId.Value}': {ack.Error.Description ?? $"errCode {ack.Error.ErrCode}"}.");
            }

            return ack.Seq;
        }
        catch (NatsJSApiException ex) when (opts.ExpectedLastSubjectSequence.HasValue && IsWrongLastSequence(ex.Error.ErrCode, ex.Message))
        {
            return await RecoverLostAckOrThrowAsync(
                runId,
                subject,
                opts.ExpectedLastSubjectSequence.Value,
                msgId,
                ex.Message,
                ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"JetStream run-input append failed for '{runId.Value}': {ex.Message}",
                ex);
        }
    }

    private async Task<ulong> RecoverLostAckOrThrowAsync(
        RunId runId,
        string subject,
        ulong expectedLastSubjectSequence,
        string msgId,
        string originalError,
        CancellationToken ct)
    {
        INatsJSStream? stream = await TryGetRunInputStreamAsync(ct).ConfigureAwait(false);
        if (stream is not null)
        {
            ulong? recovered = await TryFindMessageIdOnSubjectAsync(
                stream,
                subject,
                expectedLastSubjectSequence + 1,
                msgId,
                ct).ConfigureAwait(false);
            if (recovered is { } seq)
            {
                return seq;
            }
        }

        throw new InvalidOperationException(
            $"Expected last subject sequence {expectedLastSubjectSequence} for run '{runId.Value}', " +
            $"but stream head diverged ({originalError}).");
    }

    private static async Task<ulong?> TryFindMessageIdOnSubjectAsync(
        INatsJSStream stream,
        string subject,
        ulong startSeq,
        string msgId,
        CancellationToken ct)
    {
        ulong nextSeq = Math.Max(1UL, startSeq);
        ulong lastSeq = stream.Info.State.LastSeq;

        for (int scanned = 0; scanned < MaxLostAckScanCount && nextSeq <= lastSeq; scanned++)
        {
            NatsMsg<byte[]> msg = await stream.GetDirectAsync(
                new StreamMsgGetRequest { Seq = nextSeq, NextBySubj = subject },
                NatsRawSerializer<byte[]>.Default,
                ct).ConfigureAwait(false);

            if (msg.Headers?.Code == StreamNotFoundHttpCode)
            {
                break;
            }

            if (msg.Headers is not null
                && msg.Headers.TryGetLastValue(NatsContentHeaders.MessageId, out string? landedMsgId)
                && string.Equals(landedMsgId, msgId, StringComparison.Ordinal))
            {
                return TryReadSequenceHeader(msg.Headers) ?? nextSeq;
            }

            ulong observedSeq = TryReadSequenceHeader(msg.Headers) ?? nextSeq;
            nextSeq = observedSeq + 1;
        }

        return null;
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

    private async Task<INatsJSStream?> TryGetRunInputStreamAsync(CancellationToken ct)
    {
        try
        {
            return await _provisioner.JetStream
                .GetStreamAsync(_subjects.RunInputStream, request: null, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return null;
        }
    }

    private async Task<(NatsStatechartSnapshotRecord? Record, ulong Revision)> TryLoadSnapshotEntryAsync(
        RunId runId,
        CancellationToken ct)
    {
        INatsKVStore meta = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        NatsResult<NatsKVEntry<byte[]>> entry = await meta
            .TryGetEntryAsync<byte[]>(SnapshotKey(runId), revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return (null, 0);
        }

        return (_serializer.Deserialize<NatsStatechartSnapshotRecord>(bytes), entry.Value.Revision);
    }

    private static async Task<bool> TryPutSnapshotCasAsync(
        INatsKVStore meta,
        string key,
        byte[] payload,
        ulong expectedRevision,
        CancellationToken ct)
    {
        try
        {
            _ = expectedRevision == 0
                ? await meta.CreateAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false)
                : await meta.UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
            return true;
        }
        catch (NatsKVCreateException)
        {
            return false;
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

    private static (string PayloadType, string PayloadJson, WorkPriorityLane Lane) EncodeEffect(
        RunId runId,
        ulong sequence,
        int index,
        MachineEffect effect)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("runId"u8, runId.Value);
            writer.WriteNumber("sequence"u8, sequence);
            writer.WriteNumber("effectIndex"u8, index);
            WriteEffectFields(writer, effect, out string payloadType, out WorkPriorityLane lane);
            writer.WriteEndObject();
            writer.Flush();
            return (payloadType, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), lane);
        }
    }

    private static void WriteEffectFields(
        Utf8JsonWriter writer,
        MachineEffect effect,
        out string payloadType,
        out WorkPriorityLane lane)
    {
        switch (effect)
        {
            case SpawnAgentEffect spawn:
                payloadType = "fx.spawn_agent";
                lane = WorkPriorityLane.P2BatchFactory;
                writer.WriteString("agentSlug"u8, spawn.AgentSlug);
                writer.WriteString("stateId"u8, spawn.StateId);
                writer.WriteString("promptTemplate"u8, spawn.PromptTemplate);
                break;

            case EvaluateGateEffect gate:
                payloadType = "fx.evaluate_gate";
                lane = WorkPriorityLane.P1InFlightAndWarmForks;
                writer.WriteString("gateName"u8, gate.GateName);
                writer.WriteString("stateId"u8, gate.StateId);
                break;

            case ParkForHumanEffect park:
                payloadType = "fx.park_for_human";
                lane = WorkPriorityLane.P0Interactive;
                writer.WriteString("reason"u8, park.Reason);
                writer.WriteString("resumeStateId"u8, park.ResumeStateId);
                break;

            case EscalateEffect escalate:
                payloadType = "fx.escalate";
                lane = WorkPriorityLane.P0Interactive;
                writer.WriteString("reason"u8, escalate.Reason);
                writer.WriteString("stateId"u8, escalate.StateId);
                break;

            case CompleteRunEffect complete:
                payloadType = "fx.complete_run";
                lane = WorkPriorityLane.P1InFlightAndWarmForks;
                writer.WriteString("outcome"u8, complete.Outcome);
                writer.WriteString("stateId"u8, complete.StateId);
                break;

            default:
                throw new NotSupportedException($"Unsupported MachineEffect type '{effect.GetType().Name}'.");
        }
    }

    private static string BuildInputMessageId(RunId runId, string inputId) =>
        $"runin:{SubjectRegistry.SanitizeToken(runId.Value)}:{SubjectRegistry.SanitizeToken(inputId)}";

    private static string SnapshotKey(RunId runId) =>
        $"run.snap.{SubjectRegistry.SanitizeToken(runId.Value)}";

    private static bool IsWrongLastSequence(int? errCode, string? message) =>
        errCode == WrongLastSequenceErrCode
        || (message?.Contains("wrong last sequence", StringComparison.OrdinalIgnoreCase) == true);

    private static ulong? TryReadSequenceHeader(NatsHeaders? headers)
    {
        if (headers is not null
            && headers.TryGetLastValue("Nats-Sequence", out string? rawSeq)
            && ulong.TryParse(rawSeq, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong seq))
        {
            return seq;
        }

        return null;
    }
}
