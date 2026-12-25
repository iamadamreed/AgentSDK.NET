using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Telemetry;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Queue;

/// <summary>
/// JetStream-backed distributed <see cref="IWorkQueue"/> supporting priority ordering, warm-cache fork preemption,
/// host-affinity failover, capability routing, explicit <c>AckProgress</c> heartbeats, idempotency memoization,
/// fleet-wide quota backoff, W3C trace/baggage propagation, and <c>MAX_DELIVERIES</c> advisory dead-lettering.
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches the canonical IWorkQueue naming convention.")]
public sealed class NatsWorkQueue : IWorkQueue, IAsyncDisposable
{
    private const int ServerMaxDeliver = 10;
    private const int FetchBatchSize = 16;
    private const int MaxQuotaCasAttempts = 8;
    private const int WrongLastSequenceErrCode = 10071;
    private const int MaxPriorityGroupLength = 16;
    private static readonly TimeSpan MinQuotaTtl = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FetchExpires = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinHeartbeatInterval = TimeSpan.FromMilliseconds(25);
    private static readonly WorkPriorityLane[] PriorityLanes =
    [
        WorkPriorityLane.P0Interactive,
        WorkPriorityLane.P1InFlightAndWarmForks,
        WorkPriorityLane.P2BatchFactory,
    ];

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly NatsWorkerRegistry _workerRegistry;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly Action<DeadLetterAdvisory>? _onDeadLetter;
    private readonly NatsFabricOptions _options;
    private readonly IHostAdmissionController? _admissionController;
    private readonly ICrashLoopBreaker? _crashLoopBreaker;
    private readonly SemaphoreSlim _consumerGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ActiveLeaseState> _leases = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<WorkPriorityLane, INatsJSConsumer> _laneConsumers = new();
    private INatsKVStore? _metaStore;
    private CancellationTokenSource? _advisoryCts;
    private Task? _advisoryTask;
    private int _advisoryStarted;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsWorkQueue"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="provisioner">Fabric provisioner providing JetStream and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="workerRegistry">Distributed worker presence registry.</param>
    /// <param name="serializer">Wire serializer for envelopes and metadata.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="onDeadLetter">Optional callback invoked when an item is escalated to dead-letter.</param>
    /// <param name="options">Optional fabric options supplying AckWait, AckProgress, and profile settings.</param>
    /// <param name="admissionController">Optional host admission controller gating queue pulls.</param>
    /// <param name="crashLoopBreaker">Optional crash-loop circuit breaker pausing pulls for open providers.</param>
    public NatsWorkQueue(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        NatsWorkerRegistry workerRegistry,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null,
        Action<DeadLetterAdvisory>? onDeadLetter = null,
        NatsFabricOptions? options = null,
        IHostAdmissionController? admissionController = null,
        ICrashLoopBreaker? crashLoopBreaker = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(workerRegistry);
        ArgumentNullException.ThrowIfNull(serializer);

        _connection = connection;
        _provisioner = provisioner;
        _subjects = subjects;
        _workerRegistry = workerRegistry;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onDeadLetter = onDeadLetter;
        _options = options ?? new NatsFabricOptions();
        _admissionController = admissionController;
        _crashLoopBreaker = crashLoopBreaker;
    }

    /// <summary>
    /// Starts the background subscription to JetStream <c>MAX_DELIVERIES</c> advisories so poison messages
    /// are recorded, deleted from <c>&lt;P&gt;_FX</c>, and escalated without stalling the stream ack floor.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAdvisoryListenerAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (Interlocked.CompareExchange(ref _advisoryStarted, 1, 0) != 0)
        {
            return;
        }

        _advisoryCts = new CancellationTokenSource();
        CancellationToken loopCt = _advisoryCts.Token;

        INatsSub<byte[]> sub = await _connection
            .SubscribeCoreAsync<byte[]>(
                _subjects.MaxDeliveriesAdvisorySubject(),
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: ct)
            .ConfigureAwait(false);
        await _connection.PingAsync(ct).ConfigureAwait(false);

        _advisoryTask = Task.Run(() => RunAdvisoryLoopAsync(sub, loopCt), CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<WorkResult?> EnqueueAsync(WorkItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateWorkItem(item);

        WorkResult? memoized = await TryGetMemoizedResultAsync(item.IdempotencyKey, ct).ConfigureAwait(false);
        if (memoized is not null)
        {
            return memoized;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        (string targetSubject, bool isHostAffinity, string? originalPreferredWorkerId) =
            await ResolveTargetSubjectAsync(item, now, ct).ConfigureAwait(false);

        NatsWorkItemEnvelope envelope = new(
            item,
            targetSubject,
            isHostAffinity,
            originalPreferredWorkerId,
            now);

        byte[] payload = _serializer.Serialize(envelope).ToArray();
        string msgId = string.Concat("fx:", item.IdempotencyKey);
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);
        NatsTracePropagator.InjectCurrent(headers);

        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                targetSubject,
                payload,
                NatsRawSerializer<byte[]>.Default,
                new NatsJSPubOpts { MsgId = msgId },
                headers,
                ct)
            .ConfigureAwait(false);
        if (ack.Duplicate)
        {
            return null;
        }

        ack.EnsureSuccess();

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        byte[] itemBytes = _serializer.Serialize(item).ToArray();
        await meta.PutAsync(ItemMetaKey(ack.Seq), itemBytes, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        return null;
    }

    /// <inheritdoc />
    public Task RegisterWorkerAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _workerRegistry.UpsertHeartbeatAsync(worker, ct: ct);
    }

    /// <inheritdoc />
    public async Task<WorkLease?> TryDequeueAsync(WorkerCapabilityAdvertisement worker, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (worker.HeartbeatExpiresAtUtc <= now || worker.ActiveSlots >= worker.MaxConcurrency)
        {
            return null;
        }

        bool hasAdmissionSlot = false;
        if (_admissionController is not null)
        {
            AdmissionDecision decision = await _admissionController
                .TryAdmitProcessAsync(Environment.CurrentDirectory, tempDirectory: null, ct)
                .ConfigureAwait(false);
            if (!decision.Admitted)
            {
                return null;
            }

            hasAdmissionSlot = true;
        }

        try
        {
            WorkLease? lease = await FetchAndSelectLeaseAsync(worker, now, hasAdmissionSlot, ct).ConfigureAwait(false);
            if (lease is not null)
            {
                hasAdmissionSlot = false;
            }

            return lease;
        }
        finally
        {
            if (hasAdmissionSlot)
            {
                _admissionController?.ReleaseProcessSlot();
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> AckAsync(string leaseId, WorkResult result, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        ArgumentNullException.ThrowIfNull(result);

        if (!_leases.TryRemove(leaseId, out ActiveLeaseState? state))
        {
            return false;
        }

        state.StopHeartbeat();
        ReleaseAdmissionSlot(state);

        try
        {
            WorkResult stored = result.CompletedAtUtc == default
                ? result with { CompletedAtUtc = _timeProvider.GetUtcNow() }
                : result;

            INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
            byte[] bytes = _serializer.Serialize(stored).ToArray();
            await meta.PutAsync(MemoKey(state.Lease.Item.IdempotencyKey), bytes, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);

            await state.Message.AckAsync(new AckOpts { DoubleAck = true }, cancellationToken: ct).ConfigureAwait(false);
            state.CompleteActivity(succeeded: stored.Succeeded, error: stored.ErrorMessage);
            return true;
        }
        catch (Exception ex)
        {
            state.CompleteActivity(succeeded: false, error: ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> AckProgressAsync(
        string leaseId,
        TimeSpan? extension = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        if (extension is { } extValue && extValue <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(extension), extValue, "Extension must be positive.");
        }

        if (!_leases.TryGetValue(leaseId, out ActiveLeaseState? state))
        {
            return false;
        }

        await state.Message.AckProgressAsync(cancellationToken: ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public Task<bool> NackAsync(string leaseId, string? reason = null, CancellationToken ct = default) =>
        NackInternalAsync(leaseId, nakDelay: TimeSpan.Zero, reason, ct);

    /// <summary>
    /// Negatively acknowledges a lease with an explicit JetStream <see cref="AckOpts.NakDelay"/> backoff
    /// before redelivery.
    /// </summary>
    /// <param name="leaseId">Active lease identifier.</param>
    /// <param name="nakDelay">Redelivery delay passed via <see cref="AckOpts.NakDelay"/> (clamped to non-negative).</param>
    /// <param name="reason">Optional diagnostic reason.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> NackWithDelayAsync(
        string leaseId,
        TimeSpan nakDelay,
        string? reason = null,
        CancellationToken ct = default) =>
        NackInternalAsync(leaseId, nakDelay < TimeSpan.Zero ? TimeSpan.Zero : nakDelay, reason, ct);

    private async Task<bool> NackInternalAsync(
        string leaseId,
        TimeSpan nakDelay,
        string? reason,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);

        if (!_leases.TryRemove(leaseId, out ActiveLeaseState? state))
        {
            return false;
        }

        state.StopHeartbeat();
        ReleaseAdmissionSlot(state);

        try
        {
            if (state.Lease.DeliveryAttempt >= state.Lease.Item.MaxDeliver)
            {
                string effectiveReason = string.IsNullOrWhiteSpace(reason)
                    ? "Maximum delivery attempts exhausted."
                    : reason;
                await TerminateAndDeadLetterAsync(
                    state.Message,
                    state.Lease.Item,
                    state.Lease.DeliveryAttempt,
                    effectiveReason,
                    state.Lease.WorkerId,
                    ct).ConfigureAwait(false);
            }
            else
            {
                AckOpts nakOpts = new() { NakDelay = nakDelay };
                await state.Message.NakAsync(nakOpts, cancellationToken: ct).ConfigureAwait(false);
                INatsJSConsumer laneConsumer = await GetLaneConsumerAsync(state.Lease.Item.Lane, ct).ConfigureAwait(false);
                await laneConsumer.RefreshAsync(ct).ConfigureAwait(false);
            }

            state.CompleteActivity(succeeded: false, error: reason);
            return true;
        }
        catch (Exception ex)
        {
            state.CompleteActivity(succeeded: false, error: ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ReportAccountQuotaAsync(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset resetsAtUtc,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = QuotaKey(provider.Value, accountId.Value);

        for (int attempt = 0; attempt < MaxQuotaCasAttempts; attempt++)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            (bool done, ulong expectedRevision) = await EvaluateExistingQuotaAsync(meta, key, resetsAtUtc, now, ct)
                .ConfigureAwait(false);
            if (done)
            {
                return;
            }

            TimeSpan clampedTtl = ClampQuotaTtl(resetsAtUtc - now);
            NatsQuotaRecord record = new(provider.Value, accountId.Value, resetsAtUtc, now);
            byte[] payload = _serializer.Serialize(record).ToArray();

            if (await TryCompareAndSwapQuotaAsync(meta, key, payload, expectedRevision, clampedTtl, ct)
                .ConfigureAwait(false))
            {
                return;
            }
        }

        throw new FabricUnavailableException(
            $"Exceeded {MaxQuotaCasAttempts} monotonic CAS attempts updating quota key '{key}'.");
    }

    internal static TimeSpan ClampQuotaTtl(TimeSpan remaining) =>
        remaining < MinQuotaTtl ? MinQuotaTtl : remaining;

    private async Task<(bool Done, ulong ExpectedRevision)> EvaluateExistingQuotaAsync(
        INatsKVStore meta,
        string key,
        DateTimeOffset resetsAtUtc,
        DateTimeOffset now,
        CancellationToken ct)
    {
        NatsResult<NatsKVEntry<byte[]>> existing = await meta
            .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (resetsAtUtc <= now)
        {
            if (existing.Success
                && existing.Value.Operation == NatsKVOperation.Put
                && existing.Value.Value is { Length: > 0 } staleBytes)
            {
                NatsQuotaRecord current = _serializer.Deserialize<NatsQuotaRecord>(staleBytes);
                if (current.ResetsAtUtc > now)
                {
                    return (true, existing.Value.Revision);
                }
            }

            await meta.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
            return (true, 0);
        }

        if (!existing.Success)
        {
            return (false, 0);
        }

        ulong revision = existing.Value.Revision;
        if (existing.Value.Operation == NatsKVOperation.Put
            && existing.Value.Value is { Length: > 0 } existingBytes)
        {
            NatsQuotaRecord current = _serializer.Deserialize<NatsQuotaRecord>(existingBytes);
            if (current.ResetsAtUtc >= resetsAtUtc)
            {
                return (true, revision);
            }
        }

        return (false, revision);
    }

    private static async Task<bool> TryCompareAndSwapQuotaAsync(
        INatsKVStore meta,
        string key,
        byte[] payload,
        ulong expectedRevision,
        TimeSpan clampedTtl,
        CancellationToken ct)
    {
        _ = clampedTtl;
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

    /// <inheritdoc />
    public async Task<WorkResult?> TryGetMemoizedResultAsync(string idempotencyKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        NatsResult<NatsKVEntry<byte[]>> entry = await meta
            .TryGetEntryAsync<byte[]>(MemoKey(idempotencyKey), revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return null;
        }

        return _serializer.Deserialize<WorkResult>(bytes);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeadLetterAdvisory>> GetDeadLettersAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        List<DeadLetterAdvisory> result = [];

        try
        {
            await foreach (string key in meta.GetKeysAsync(["dlq.>"], cancellationToken: ct).ConfigureAwait(false))
            {
                NatsResult<NatsKVEntry<byte[]>> entry = await meta
                    .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                    .ConfigureAwait(false);
                if (entry.Success
                    && entry.Value.Operation == NatsKVOperation.Put
                    && entry.Value.Value is { Length: > 0 } bytes)
                {
                    result.Add(_serializer.Deserialize<DeadLetterAdvisory>(bytes));
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            return [];
        }

        result.Sort(static (left, right) => left.DeadLetteredAtUtc.CompareTo(right.DeadLetteredAtUtc));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_advisoryCts is not null)
        {
            await _advisoryCts.CancelAsync().ConfigureAwait(false);
        }

        if (_advisoryTask is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // Awaiting our own background advisory listener task during shutdown.
                await _advisoryTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        _advisoryCts?.Dispose();

        foreach (KeyValuePair<string, ActiveLeaseState> pair in _leases)
        {
            if (_leases.TryRemove(pair.Key, out ActiveLeaseState? state))
            {
                state.StopHeartbeat();
                ReleaseAdmissionSlot(state);
                state.CompleteActivity(succeeded: false, error: "Queue disposed.");
            }
        }

        _consumerGate.Dispose();
    }

    private async Task<WorkLease?> FetchAndSelectLeaseAsync(
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        bool hasAdmissionSlot,
        CancellationToken ct)
    {
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas = await LoadActiveQuotasAsync(now, ct).ConfigureAwait(false);

        foreach (WorkPriorityLane lane in PriorityLanes)
        {
            WorkLease? lease = await TryFetchFromLaneAsync(lane, worker, quotas, now, hasAdmissionSlot, ct)
                .ConfigureAwait(false);
            if (lease is not null)
            {
                return lease;
            }
        }

        return null;
    }

    private async Task<WorkLease?> TryFetchFromLaneAsync(
        WorkPriorityLane lane,
        WorkerCapabilityAdvertisement worker,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now,
        bool hasAdmissionSlot,
        CancellationToken ct)
    {
        INatsJSConsumer consumer = await GetLaneConsumerAsync(lane, ct).ConfigureAwait(false);
        List<CandidateMessage> eligible = [];
        List<INatsJSMsg<byte[]>> toNak = [];

        NatsJSFetchOpts fetchOpts = new()
        {
            MaxMsgs = FetchBatchSize,
            Expires = FetchExpires,
        };

        await foreach (NatsJSMsg<byte[]> msg in consumer
            .FetchNoWaitAsync<byte[]>(fetchOpts, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false))
        {
            await ClassifyFetchedMessageAsync(msg, worker, quotas, now, eligible, toNak, ct).ConfigureAwait(false);
        }

        CandidateMessage? selected = SelectBestCandidate(eligible, now);
        foreach (CandidateMessage candidate in eligible)
        {
            if (!ReferenceEquals(candidate, selected))
            {
                toNak.Add(candidate.Message);
            }
        }

        foreach (INatsJSMsg<byte[]> msg in toNak)
        {
            await msg.NakAsync(new AckOpts { NakDelay = TimeSpan.Zero }, cancellationToken: ct).ConfigureAwait(false);
        }

        if (toNak.Count > 0)
        {
            // Synchronize with the JetStream consumer actor so immediate pulls see NAK'd items.
            await consumer.RefreshAsync(ct).ConfigureAwait(false);
        }

        if (selected is null)
        {
            return null;
        }

        if (selected.StreamSequence > 0)
        {
            await RecordLeaseAttemptCountAsync(selected.StreamSequence, selected.DeliveryAttempt, ct)
                .ConfigureAwait(false);
        }

        return CreateActiveLease(selected, worker.WorkerId, now, hasAdmissionSlot);
    }

    private async Task ClassifyFetchedMessageAsync(
        NatsJSMsg<byte[]> msg,
        WorkerCapabilityAdvertisement worker,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now,
        List<CandidateMessage> eligible,
        List<INatsJSMsg<byte[]>> toNak,
        CancellationToken ct)
    {
        NatsWorkItemEnvelope? envelope = await TryDeserializeEnvelopeAsync(msg, ct).ConfigureAwait(false);
        if (envelope is null)
        {
            return;
        }

        ulong streamSeq = msg.Metadata?.Sequence.Stream ?? 0UL;
        int previousLeases = streamSeq > 0
            ? await GetLeaseAttemptCountAsync(streamSeq, ct).ConfigureAwait(false)
            : (int)(msg.Metadata?.NumDelivered ?? 1UL) - 1;
        int nextAttempt = previousLeases + 1;
        if (nextAttempt > envelope.Item.MaxDeliver)
        {
            await TerminateAndDeadLetterAsync(
                msg,
                envelope.Item,
                previousLeases,
                "Maximum delivery attempts exhausted.",
                lastWorkerId: null,
                ct).ConfigureAwait(false);
            return;
        }

        MatchResult matchResult = await TryMatchWorkerAsync(envelope, worker, quotas, now, ct).ConfigureAwait(false);
        if (!matchResult.Matched)
        {
            toNak.Add(msg);
            return;
        }

        eligible.Add(new CandidateMessage(
            msg,
            envelope,
            streamSeq,
            nextAttempt,
            matchResult.AssignedProvider,
            matchResult.WasAffinityFailover));
    }

    private async Task<NatsWorkItemEnvelope?> TryDeserializeEnvelopeAsync(NatsJSMsg<byte[]> msg, CancellationToken ct)
    {
        if (msg.Data is not { Length: > 0 } payload)
        {
            await msg.AckTerminateAsync(
                new AckOpts { TerminateReason = "Empty work-queue payload." },
                cancellationToken: ct).ConfigureAwait(false);
            return null;
        }

        try
        {
            return _serializer.Deserialize<NatsWorkItemEnvelope>(payload);
        }
        catch (Exception ex)
        {
            await msg.AckTerminateAsync(
                new AckOpts { TerminateReason = $"Corrupt work-queue payload: {ex.Message}" },
                cancellationToken: ct).ConfigureAwait(false);
            return null;
        }
    }

    private async Task<MatchResult> TryMatchWorkerAsync(
        NatsWorkItemEnvelope envelope,
        WorkerCapabilityAdvertisement worker,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now,
        CancellationToken ct)
    {
        WorkItem item = envelope.Item;
        bool wasAffinityFailover = envelope.OriginalPreferredWorkerId is not null;

        if (item.RoutingMode == RoutingMode.HostAffinity && item.PreferredWorkerId is { } preferredWorkerId)
        {
            if (preferredWorkerId != worker.WorkerId)
            {
                NatsWorkerHeartbeatRecord? preferred = await _workerRegistry
                    .GetWorkerAsync(preferredWorkerId, ct)
                    .ConfigureAwait(false);
                if (preferred is not null && preferred.Advertisement.HeartbeatExpiresAtUtc > now)
                {
                    return MatchResult.NoMatch;
                }

                wasAffinityFailover = true;
            }
        }

        if (!ContainsAllOrdinal(worker.PlacementTags, item.PlacementTags)
            || !ContainsAllOrdinal(worker.HostCapabilities, item.RequiredHostCapabilities))
        {
            return MatchResult.NoMatch;
        }

        if (item.RequiredToolchains.Count > 0
            && !WorkerToolchainProbe.SatisfiesAll(worker.InstalledToolchains, item.RequiredToolchains))
        {
            return MatchResult.NoMatch;
        }

        if (!TryMatchProvider(item, worker, quotas, now, out AgentProviderId? assignedProvider))
        {
            return MatchResult.NoMatch;
        }

        return new MatchResult(Matched: true, assignedProvider, wasAffinityFailover);
    }

    private bool TryMatchProvider(
        WorkItem item,
        WorkerCapabilityAdvertisement worker,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now,
        out AgentProviderId? assignedProvider)
    {
        assignedProvider = null;

        AccountId? pinnedAccount = item.PreferredAccountId;
        if (pinnedAccount is { } acct && worker.ThrottledAccounts.Contains(acct))
        {
            return false;
        }

        bool hasExplicitConstraint = item.RequiredProvider is not null || item.FallbackProviders.Count > 0;
        if (hasExplicitConstraint)
        {
            if (item.RequiredProvider is { } required && CanRunProvider(required, pinnedAccount, worker, quotas, now))
            {
                assignedProvider = required;
                return true;
            }

            foreach (AgentProviderId fallback in item.FallbackProviders)
            {
                if (CanRunProvider(fallback, pinnedAccount, worker, quotas, now))
                {
                    assignedProvider = fallback;
                    return true;
                }
            }

            return false;
        }

        if (worker.SupportedProviders.Count == 0)
        {
            return pinnedAccount is null || !IsAccountThrottledForAnyProvider(pinnedAccount.Value, quotas, now);
        }

        foreach (AgentProviderId supported in worker.SupportedProviders)
        {
            if (!IsAccountThrottled(supported, pinnedAccount, quotas, now) && !IsProviderCircuitOpen(supported))
            {
                assignedProvider = supported;
                return true;
            }
        }

        return false;
    }

    private bool CanRunProvider(
        AgentProviderId provider,
        AccountId? pinnedAccount,
        WorkerCapabilityAdvertisement worker,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now) =>
        worker.SupportedProviders.Contains(provider)
        && !IsAccountThrottled(provider, pinnedAccount, quotas, now)
        && !IsProviderCircuitOpen(provider);

    private bool IsProviderCircuitOpen(AgentProviderId provider) =>
        _crashLoopBreaker is not null
        && _crashLoopBreaker.GetState(string.Concat("provider:", provider.Value)) == CircuitState.Open;

    private WorkLease CreateActiveLease(
        CandidateMessage selected,
        WorkerId workerId,
        DateTimeOffset now,
        bool hasAdmissionSlot)
    {
        WorkItem item = selected.Envelope.Item;
        string leaseId = string.Concat("nats-lease-", Guid.NewGuid().ToString("N"));
        WorkLease lease = new(
            LeaseId: leaseId,
            Item: item,
            WorkerId: workerId,
            AssignedProvider: selected.AssignedProvider,
            AssignedAccountId: item.PreferredAccountId,
            DeliveryAttempt: selected.DeliveryAttempt,
            LeasedAtUtc: now,
            ExpiresAtUtc: now + item.AckWait,
            WasAffinityFailover: selected.WasAffinityFailover);

        Activity? activity = NatsTracePropagator.StartConsumerActivity(
            "agentsdk.workqueue.process",
            selected.Message.Headers);
        activity?.SetTag(AgentSdkDiagnostics.ConversationIdTag, item.RootRunId.Value);
        if (selected.AssignedProvider is { } provider)
        {
            activity?.SetTag(AgentSdkDiagnostics.ProviderNameTag, provider.Value);
        }

        ActiveLeaseState state = new(lease, selected.Message, activity, hasAdmissionSlot);
        TimeSpan interval = ComputeHeartbeatInterval(item.AckWait);
        state.StartHeartbeat(_timeProvider, interval);
        _leases[leaseId] = state;
        return lease;
    }

    private TimeSpan ComputeHeartbeatInterval(TimeSpan itemAckWait)
    {
        TimeSpan third = TimeSpan.FromTicks(itemAckWait.Ticks / 3);
        TimeSpan candidate = third < _options.AckProgressInterval ? third : _options.AckProgressInterval;
        return candidate < MinHeartbeatInterval ? MinHeartbeatInterval : candidate;
    }

    private async Task<(string Subject, bool IsHostAffinity, string? OriginalPreferredWorkerId)> ResolveTargetSubjectAsync(
        WorkItem item,
        DateTimeOffset now,
        CancellationToken ct)
    {
        string providerToken = item.RequiredProvider is { } required
            ? SubjectRegistry.SanitizeToken(required.Value)
            : "any";

        if (item.RoutingMode == RoutingMode.HostAffinity && item.PreferredWorkerId is { } preferredWorkerId)
        {
            NatsWorkerHeartbeatRecord? active = await _workerRegistry
                .GetWorkerAsync(preferredWorkerId, ct)
                .ConfigureAwait(false);
            if (active is not null && active.Advertisement.HeartbeatExpiresAtUtc > now)
            {
                return (_subjects.WorkQueueHostSubject(preferredWorkerId, item.Lane), true, null);
            }

            string failoverPool = _subjects.WorkQueuePoolSubject(_options.Profile, "any", providerToken, item.Lane);
            return (failoverPool, false, preferredWorkerId.Value);
        }

        string poolSubject = _subjects.WorkQueuePoolSubject(_options.Profile, "any", providerToken, item.Lane);
        return (poolSubject, false, null);
    }

    private async Task RunAdvisoryLoopAsync(INatsSub<byte[]> sub, CancellationToken ct)
    {
        try
        {
            await using (sub.ConfigureAwait(false))
            {
                await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await HandleAdvisoryAsync(msg, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task HandleAdvisoryAsync(NatsMsg<byte[]> msg, CancellationToken ct)
    {
        if (msg.Data is not { Length: > 0 } payload)
        {
            return;
        }

        NatsJsMaxDeliverAdvisory advisory;
        try
        {
            advisory = _serializer.Deserialize<NatsJsMaxDeliverAdvisory>(payload);
        }
        catch (Exception)
        {
            return;
        }

        WorkItem item = await LoadItemMetadataOrFallbackAsync(advisory.StreamSeq, ct).ConfigureAwait(false);
        DeadLetterAdvisory dlq = new(
            item,
            Math.Max(1, advisory.Deliveries),
            "Maximum delivery attempts exhausted (JetStream advisory).",
            advisory.Timestamp ?? _timeProvider.GetUtcNow());

        await RecordDeadLetterAsync(dlq, advisory.StreamSeq, ct).ConfigureAwait(false);

        if (advisory.StreamSeq > 0)
        {
            try
            {
                await _provisioner.JetStream
                    .DeleteMessageAsync(
                        _subjects.WorkQueueStream,
                        new StreamMsgDeleteRequest { Seq = advisory.StreamSeq },
                        ct)
                    .ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (ex.Error.Code == 404)
            {
                // Already deleted or purged.
            }
        }

        _onDeadLetter?.Invoke(dlq);
    }

    private async Task<WorkItem> LoadItemMetadataOrFallbackAsync(ulong streamSeq, CancellationToken ct)
    {
        if (streamSeq > 0)
        {
            INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
            NatsResult<NatsKVEntry<byte[]>> entry = await meta
                .TryGetEntryAsync<byte[]>(ItemMetaKey(streamSeq), revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            if (entry.Success
                && entry.Value.Operation == NatsKVOperation.Put
                && entry.Value.Value is { Length: > 0 } bytes)
            {
                return _serializer.Deserialize<WorkItem>(bytes);
            }
        }

        return new WorkItem
        {
            Id = $"unknown-seq-{streamSeq}",
            IdempotencyKey = $"unknown-seq-{streamSeq}",
            RootRunId = new RunId("unknown"),
            PayloadType = "unknown",
            PayloadJson = "{}",
        };
    }

    private async Task TerminateAndDeadLetterAsync(
        INatsJSMsg<byte[]> msg,
        WorkItem item,
        int attempts,
        string reason,
        WorkerId? lastWorkerId,
        CancellationToken ct)
    {
        ulong streamSeq = msg.Metadata?.Sequence.Stream ?? 0UL;
        DeadLetterAdvisory dlq = new(item, attempts, reason, _timeProvider.GetUtcNow(), lastWorkerId);
        await RecordDeadLetterAsync(dlq, streamSeq, ct).ConfigureAwait(false);
        await msg.AckTerminateAsync(new AckOpts { TerminateReason = reason }, cancellationToken: ct)
            .ConfigureAwait(false);
        _onDeadLetter?.Invoke(dlq);
    }

    private async Task RecordDeadLetterAsync(DeadLetterAdvisory advisory, ulong streamSeq, CancellationToken ct)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = string.Concat("dlq.", SubjectRegistry.SanitizeToken(advisory.Item.Id), "-", streamSeq);
        byte[] bytes = _serializer.Serialize(advisory).ToArray();
        await meta.PutAsync(key, bytes, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<ProviderAccountKey, DateTimeOffset>> LoadActiveQuotasAsync(
        DateTimeOffset now,
        CancellationToken ct)
    {
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas = [];
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);

        try
        {
            await foreach (string key in meta.GetKeysAsync(["quota.>"], cancellationToken: ct).ConfigureAwait(false))
            {
                NatsResult<NatsKVEntry<byte[]>> entry = await meta
                    .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                    .ConfigureAwait(false);
                if (!entry.Success
                    || entry.Value.Operation != NatsKVOperation.Put
                    || entry.Value.Value is not { Length: > 0 } bytes)
                {
                    continue;
                }

                NatsQuotaRecord record = _serializer.Deserialize<NatsQuotaRecord>(bytes);
                if (record.ResetsAtUtc > now)
                {
                    quotas[new ProviderAccountKey(record.Provider, record.AccountId)] = record.ResetsAtUtc;
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            // No quota records exist yet.
        }

        return quotas;
    }

    private async Task<INatsJSConsumer> GetLaneConsumerAsync(WorkPriorityLane lane, CancellationToken ct)
    {
        if (_laneConsumers.TryGetValue(lane, out INatsJSConsumer? existing))
        {
            return existing;
        }

        await _consumerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_laneConsumers.TryGetValue(lane, out existing))
            {
                return existing;
            }

            string consumerName = $"fx_workers_{SubjectRegistry.LaneToken(lane)}";
            ConsumerConfig config = BuildLaneConsumerConfig(lane, consumerName);

            INatsJSConsumer consumer = await _provisioner.JetStream
                .CreateOrUpdateConsumerAsync(_subjects.WorkQueueStream, config, ct)
                .ConfigureAwait(false);
            _laneConsumers[lane] = consumer;
            return consumer;
        }
        finally
        {
            _consumerGate.Release();
        }
    }

    internal ConsumerConfig BuildLaneConsumerConfig(
        WorkPriorityLane lane,
        string consumerName,
        IReadOnlyList<string>? overflowPriorityGroups = null,
        WorkerId? hostAffinityWorkerId = null)
    {
        string laneToken = SubjectRegistry.LaneToken(lane);
        string[] filterSubjects = hostAffinityWorkerId is { } workerId
            ? [_subjects.WorkQueueHostSubject(workerId, lane)]
            :
            [
                $"{_subjects.SubjectPrefix}.fx.host.*.{laneToken}",
                $"{_subjects.SubjectPrefix}.fx.pool.*.*.*.{laneToken}",
            ];

        string[]? sanitizedGroups = null;
        if (overflowPriorityGroups is { Count: > 0 })
        {
            sanitizedGroups = new string[overflowPriorityGroups.Count];
            for (int i = 0; i < overflowPriorityGroups.Count; i++)
            {
                string token = SubjectRegistry.SanitizeToken(overflowPriorityGroups[i]);
                sanitizedGroups[i] = token.Length > MaxPriorityGroupLength
                    ? token[..MaxPriorityGroupLength]
                    : token;
            }
        }

        return new ConsumerConfig(consumerName)
        {
            DurableName = consumerName,
            FilterSubjects = filterSubjects,
            AckPolicy = ConsumerConfigAckPolicy.Explicit,
            AckWait = _options.DefaultAckWait,
            MaxDeliver = ServerMaxDeliver,
            PriorityPolicy = sanitizedGroups is not null ? ConsumerConfigPriorityPolicy.Overflow : default,
            PriorityGroups = sanitizedGroups,
        };
    }

    internal async Task<INatsJSConsumer> GetOrCreateHostAffinityConsumerAsync(
        WorkerId workerId,
        WorkPriorityLane lane,
        IReadOnlyList<string>? overflowPriorityGroups = null,
        CancellationToken ct = default)
    {
        string laneToken = SubjectRegistry.LaneToken(lane);
        string consumerName = $"fx_host_{SubjectRegistry.SanitizeToken(workerId.Value)}_{laneToken}";
        ConsumerConfig config = BuildLaneConsumerConfig(lane, consumerName, overflowPriorityGroups, workerId);
        return await _provisioner.JetStream
            .CreateOrUpdateConsumerAsync(_subjects.WorkQueueStream, config, ct)
            .ConfigureAwait(false);
    }

    private async Task<int> GetLeaseAttemptCountAsync(ulong streamSeq, CancellationToken ct)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        NatsResult<NatsKVEntry<byte[]>> entry = await meta
            .TryGetEntryAsync<byte[]>(LeaseAttemptKey(streamSeq), revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: >= 4 } bytes)
        {
            return 0;
        }

        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private async Task RecordLeaseAttemptCountAsync(ulong streamSeq, int attempt, CancellationToken ct)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        byte[] buffer = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, attempt);
        await meta.PutAsync(LeaseAttemptKey(streamSeq), buffer, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);
    }

    private async Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct)
    {
        if (_metaStore is not null)
        {
            return _metaStore;
        }

        _metaStore = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        return _metaStore;
    }

    private void ReleaseAdmissionSlot(ActiveLeaseState state)
    {
        if (state.TryReleaseAdmissionSlot())
        {
            _admissionController?.ReleaseProcessSlot();
        }
    }

    private static CandidateMessage? SelectBestCandidate(List<CandidateMessage> eligible, DateTimeOffset now)
    {
        CandidateMessage? best = null;
        foreach (CandidateMessage candidate in eligible)
        {
            if (best is null || ComparePriority(candidate, best, now) < 0)
            {
                best = candidate;
            }
        }

        return best;
    }

    private static int ComparePriority(CandidateMessage left, CandidateMessage right, DateTimeOffset now)
    {
        int laneCmp = ((int)left.Envelope.Item.Lane).CompareTo((int)right.Envelope.Item.Lane);
        if (laneCmp != 0)
        {
            return laneCmp;
        }

        if (left.Envelope.Item.Lane == WorkPriorityLane.P1InFlightAndWarmForks)
        {
            bool leftWarm = left.Envelope.Item.CacheWarmUntilUtc is { } lw && lw > now;
            bool rightWarm = right.Envelope.Item.CacheWarmUntilUtc is { } rw && rw > now;
            if (leftWarm != rightWarm)
            {
                return leftWarm ? -1 : 1;
            }

            if (leftWarm)
            {
                int expiryCmp = left.Envelope.Item.CacheWarmUntilUtc!.Value.CompareTo(
                    right.Envelope.Item.CacheWarmUntilUtc!.Value);
                if (expiryCmp != 0)
                {
                    return expiryCmp;
                }
            }
        }

        return left.StreamSequence.CompareTo(right.StreamSequence);
    }

    private static bool IsAccountThrottled(
        AgentProviderId provider,
        AccountId? accountId,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now) =>
        accountId is { } acct
        && quotas.TryGetValue(new ProviderAccountKey(provider.Value, acct.Value), out DateTimeOffset resetUtc)
        && resetUtc > now;

    private static bool IsAccountThrottledForAnyProvider(
        AccountId accountId,
        Dictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now)
    {
        foreach (KeyValuePair<ProviderAccountKey, DateTimeOffset> entry in quotas)
        {
            if (string.Equals(entry.Key.AccountId, accountId.Value, StringComparison.Ordinal) && entry.Value > now)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAllOrdinal(IReadOnlyList<string> available, IReadOnlyList<string> required)
    {
        for (int i = 0; i < required.Count; i++)
        {
            string target = required[i];
            bool found = false;
            for (int j = 0; j < available.Count; j++)
            {
                if (string.Equals(available[j], target, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateWorkItem(WorkItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
        {
            throw new ArgumentException("Work item Id must not be empty.", nameof(item));
        }

        if (string.IsNullOrWhiteSpace(item.IdempotencyKey))
        {
            throw new ArgumentException("Work item IdempotencyKey must not be empty.", nameof(item));
        }

        if (string.IsNullOrWhiteSpace(item.PayloadType))
        {
            throw new ArgumentException("Work item PayloadType must not be empty.", nameof(item));
        }

        if (item.PayloadJson is null)
        {
            throw new ArgumentException("Work item PayloadJson must not be null.", nameof(item));
        }

        if (item.MaxDeliver < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(item), item.MaxDeliver, "MaxDeliver must be at least 1.");
        }

        if (item.AckWait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(item), item.AckWait, "AckWait must be positive.");
        }
    }

    private static string MemoKey(string idempotencyKey) =>
        string.Concat("memo.", SubjectRegistry.SanitizeToken(idempotencyKey));

    private static string ItemMetaKey(ulong streamSeq) =>
        string.Concat("fxitem.", streamSeq);

    private static string LeaseAttemptKey(ulong streamSeq) =>
        string.Concat("fxlease.", streamSeq);

    private static string QuotaKey(string provider, string accountId) =>
        string.Concat("quota.", SubjectRegistry.SanitizeToken(provider), ".", SubjectRegistry.SanitizeToken(accountId));

    private readonly record struct ProviderAccountKey(string Provider, string AccountId);

    private readonly record struct MatchResult(bool Matched, AgentProviderId? AssignedProvider, bool WasAffinityFailover)
    {
        public static MatchResult NoMatch => new(false, null, false);
    }

    private sealed record CandidateMessage(
        INatsJSMsg<byte[]> Message,
        NatsWorkItemEnvelope Envelope,
        ulong StreamSequence,
        int DeliveryAttempt,
        AgentProviderId? AssignedProvider,
        bool WasAffinityFailover);

    private sealed class ActiveLeaseState(
        WorkLease lease,
        INatsJSMsg<byte[]> message,
        Activity? activity,
        bool hasAdmissionSlot)
    {
        private ITimer? _heartbeatTimer;
        private int _stopped;
        private int _inFlightTick;
        private int _admissionHeld = hasAdmissionSlot ? 1 : 0;

        public WorkLease Lease { get; } = lease;

        public INatsJSMsg<byte[]> Message { get; } = message;

        public void StartHeartbeat(TimeProvider timeProvider, TimeSpan interval)
        {
            _heartbeatTimer = timeProvider.CreateTimer(OnTick, state: null, interval, interval);
        }

        public void StopHeartbeat()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 0)
            {
                _heartbeatTimer?.Dispose();
                _heartbeatTimer = null;
            }
        }

        public bool TryReleaseAdmissionSlot() => Interlocked.Exchange(ref _admissionHeld, 0) != 0;

        public void CompleteActivity(bool succeeded, string? error)
        {
            if (activity is null)
            {
                return;
            }

            if (!succeeded)
            {
                activity.SetStatus(ActivityStatusCode.Error, error);
                if (!string.IsNullOrWhiteSpace(error))
                {
                    activity.SetTag(AgentSdkDiagnostics.ErrorTypeTag, error);
                }
            }
            else
            {
                activity.SetStatus(ActivityStatusCode.Ok);
            }

            activity.Dispose();
        }

        private void OnTick(object? state)
        {
            if (Volatile.Read(ref _stopped) != 0 || Interlocked.CompareExchange(ref _inFlightTick, 1, 0) != 0)
            {
                return;
            }

            _ = SendProgressAsync();
        }

        private async Task SendProgressAsync()
        {
            try
            {
                if (Volatile.Read(ref _stopped) == 0)
                {
                    await Message.AckProgressAsync().ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Transient disconnect or already acknowledged; next tick or terminal Ack/Nack handles cleanup.
            }
            finally
            {
                Volatile.Write(ref _inFlightTick, 0);
            }
        }
    }
}
