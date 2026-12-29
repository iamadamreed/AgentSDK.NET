using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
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
    private const int MaxPriorityGroupLength = 16;
    private const string QuotaWildcard = "quota.>";
    private static readonly TimeSpan MinQuotaTtl = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FetchExpires = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinHeartbeatInterval = TimeSpan.FromMilliseconds(25);
    private static readonly WorkPriorityLane[] PriorityLanes =
    [
        WorkPriorityLane.P0Interactive,
        WorkPriorityLane.P1InFlightAndWarmForks,
        WorkPriorityLane.P2BatchFactory,
    ];
    private static readonly ReadOnlyMemory<byte>[] SmallAttemptBytes = CreateSmallAttemptBytes();

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly NatsWorkerRegistry _workerRegistry;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly Action<DeadLetterAdvisory>? _onDeadLetter;
    private readonly NatsFabricOptions _options;
    private readonly IHostAdmissionController? _admissionController;
    private readonly WorkItemMatcher _matcher;
    private readonly WorkQueueAdvisoryListener _advisoryListener;
    private readonly SemaphoreSlim _consumerGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ActiveLeaseState> _leases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<WorkPriorityLane, INatsJSConsumer> _laneConsumers = new();
    private readonly ConcurrentDictionary<(WorkerId WorkerId, WorkPriorityLane Lane), INatsJSConsumer> _strictHostConsumers = new();
    private readonly ConcurrentDictionary<WorkItemMatcher.ProviderAccountKey, DateTimeOffset> _quotaCache = new();
    private readonly Lock _quotaWatchGate = new();

    private CancellationTokenSource? _quotaWatchCts;
    private Task? _quotaWatchTask;
    private int _quotaCacheHydrated;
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

        _provisioner = provisioner;
        _subjects = subjects;
        _workerRegistry = workerRegistry;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onDeadLetter = onDeadLetter;
        _options = options ?? new NatsFabricOptions();
        _admissionController = admissionController;
        _matcher = new WorkItemMatcher(workerRegistry, crashLoopBreaker);
        _advisoryListener = new WorkQueueAdvisoryListener(
            connection,
            provisioner,
            subjects,
            serializer,
            _timeProvider,
            onDeadLetter,
            GetMetaStoreAsync,
            ItemMetaKey);
    }

    /// <summary>
    /// Starts the background subscription to JetStream <c>MAX_DELIVERIES</c> advisories so poison messages
    /// are recorded, deleted from <c>&lt;P&gt;_FX</c>, and escalated without stalling the stream ack floor.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task StartAdvisoryListenerAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _advisoryListener.StartAsync(ct);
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

        ReadOnlyMemory<byte> payload = _serializer.Serialize(envelope);
        string msgId = string.Concat("fx:", item.IdempotencyKey);
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);
        NatsTracePropagator.InjectCurrent(headers);

        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                targetSubject,
                payload,
                NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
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
        ReadOnlyMemory<byte> itemBytes = _serializer.Serialize(item);
        await meta.PutAsync(ItemMetaKey(ack.Seq), itemBytes, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct)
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
            ReadOnlyMemory<byte> bytes = _serializer.Serialize(stored);
            await meta.PutAsync(MemoKey(state.Lease.Item.IdempotencyKey), bytes, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct)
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
                INatsJSConsumer consumerToRefresh = state.Lease.Item.RoutingMode == RoutingMode.StrictHost
                    && state.Lease.Item.PreferredWorkerId is { } strictWorkerId
                    ? await GetStrictHostConsumerAsync(strictWorkerId, state.Lease.Item.Lane, ct).ConfigureAwait(false)
                    : await GetLaneConsumerAsync(state.Lease.Item.Lane, ct).ConfigureAwait(false);
                await consumerToRefresh.RefreshAsync(ct).ConfigureAwait(false);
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
        WorkItemMatcher.ProviderAccountKey cacheKey = new(provider.Value, accountId.Value);

        for (int attempt = 0; attempt < MaxQuotaCasAttempts; attempt++)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            (bool done, ulong expectedRevision) = await EvaluateExistingQuotaAsync(meta, key, cacheKey, resetsAtUtc, now, ct)
                .ConfigureAwait(false);
            if (done)
            {
                return;
            }

            _ = ClampQuotaTtl(resetsAtUtc - now);
            NatsQuotaRecord record = new(provider.Value, accountId.Value, resetsAtUtc, now);
            ReadOnlyMemory<byte> payload = _serializer.Serialize(record);

            (bool saved, _) = await NatsKvCasHelper
                .TryWriteCasAsync(meta, key, payload, expectedRevision, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                _quotaCache[cacheKey] = resetsAtUtc;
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
        WorkItemMatcher.ProviderAccountKey cacheKey,
        DateTimeOffset resetsAtUtc,
        DateTimeOffset now,
        CancellationToken ct)
    {
        (NatsQuotaRecord? current, ulong revision, bool found) = await NatsKvCasHelper
            .TryReadEntryAsync<NatsQuotaRecord>(meta, key, _serializer, ct)
            .ConfigureAwait(false);

        if (resetsAtUtc <= now)
        {
            if (found && current is not null && current.ResetsAtUtc > now)
            {
                _quotaCache[cacheKey] = current.ResetsAtUtc;
                return (true, revision);
            }

            await meta.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);
            _quotaCache.TryRemove(cacheKey, out _);
            return (true, 0);
        }

        if (!found)
        {
            return (false, 0);
        }

        if (current is not null && current.ResetsAtUtc >= resetsAtUtc)
        {
            _quotaCache[cacheKey] = current.ResetsAtUtc;
            return (true, revision);
        }

        return (false, revision);
    }

    /// <inheritdoc />
    public async Task<WorkResult?> TryGetMemoizedResultAsync(string idempotencyKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        (WorkResult? result, _, bool found) = await NatsKvCasHelper
            .TryReadEntryAsync<WorkResult>(meta, MemoKey(idempotencyKey), _serializer, ct)
            .ConfigureAwait(false);
        return found ? result : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeadLetterAdvisory>> GetDeadLettersAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        List<(string Key, ulong Revision, DeadLetterAdvisory Value)> entries = await NatsKvScanHelper
            .ReadAllAsync<DeadLetterAdvisory>(meta, _serializer, ["dlq.>"], ct)
            .ConfigureAwait(false);

        List<DeadLetterAdvisory> result = new(entries.Count);
        foreach ((_, _, DeadLetterAdvisory advisory) in entries)
        {
            result.Add(advisory);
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

        await _advisoryListener.DisposeAsync().ConfigureAwait(false);

        CancellationTokenSource? quotaCts;
        Task? quotaTask;
        using (_quotaWatchGate.EnterScope())
        {
            quotaCts = _quotaWatchCts;
            quotaTask = _quotaWatchTask;
            _quotaWatchCts = null;
            _quotaWatchTask = null;
        }

        if (quotaCts is not null)
        {
            await quotaCts.CancelAsync().ConfigureAwait(false);
        }

        if (quotaTask is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // Awaiting our own background quota watch task during shutdown.
                await quotaTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        quotaCts?.Dispose();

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
        await EnsureQuotaCacheStartedAsync(ct).ConfigureAwait(false);

        foreach (WorkPriorityLane lane in PriorityLanes)
        {
            WorkLease? lease = await TryFetchFromLaneAsync(lane, worker, now, hasAdmissionSlot, ct)
                .ConfigureAwait(false);
            if (lease is not null)
            {
                return lease;
            }
        }

        return null;
    }

    private async Task EnsureQuotaCacheStartedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _quotaCacheHydrated) != 0)
        {
            return;
        }

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        await HydrateQuotaCacheAsync(meta, ct).ConfigureAwait(false);

        using (_quotaWatchGate.EnterScope())
        {
            if (_quotaWatchTask is not null || Volatile.Read(ref _disposed) != 0)
            {
                Volatile.Write(ref _quotaCacheHydrated, 1);
                return;
            }

            _quotaWatchCts = new CancellationTokenSource();
            CancellationToken watchCt = _quotaWatchCts.Token;
            _quotaWatchTask = BackgroundTaskRunner.RunDetached(
                () => NatsKvWatchRunner.RunAsync(
                    meta,
                    (entry, _) =>
                    {
                        ApplyQuotaWatchEntry(entry);
                        return ValueTask.CompletedTask;
                    },
                    [QuotaWildcard],
                    onRehydrate: rehydrateCt => HydrateQuotaCacheAsync(meta, rehydrateCt),
                    watchCt));
            Volatile.Write(ref _quotaCacheHydrated, 1);
        }
    }

    private async Task HydrateQuotaCacheAsync(INatsKVStore meta, CancellationToken ct)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<(string Key, ulong Revision, NatsQuotaRecord Value)> records = await NatsKvScanHelper
            .ReadAllAsync<NatsQuotaRecord>(meta, _serializer, [QuotaWildcard], ct)
            .ConfigureAwait(false);

        foreach ((_, _, NatsQuotaRecord record) in records)
        {
            WorkItemMatcher.ProviderAccountKey key = new(record.Provider, record.AccountId);
            if (record.ResetsAtUtc > now)
            {
                _quotaCache[key] = record.ResetsAtUtc;
            }
            else
            {
                _quotaCache.TryRemove(key, out _);
            }
        }
    }

    private void ApplyQuotaWatchEntry(NatsKVEntry<ReadOnlyMemory<byte>> entry)
    {
        if (entry.Operation == NatsKVOperation.Put && !entry.Value.IsEmpty)
        {
            NatsQuotaRecord record = _serializer.Deserialize<NatsQuotaRecord>(entry.Value.Span);
            WorkItemMatcher.ProviderAccountKey key = new(record.Provider, record.AccountId);
            if (record.ResetsAtUtc > _timeProvider.GetUtcNow())
            {
                _quotaCache[key] = record.ResetsAtUtc;
            }
            else
            {
                _quotaCache.TryRemove(key, out _);
            }
        }
        else if (entry.Operation is NatsKVOperation.Del or NatsKVOperation.Purge)
        {
            if (TryParseQuotaKey(entry.Key, out WorkItemMatcher.ProviderAccountKey key))
            {
                _quotaCache.TryRemove(key, out _);
            }
        }
    }

    private static bool TryParseQuotaKey(string key, out WorkItemMatcher.ProviderAccountKey parsed)
    {
        const string prefix = "quota.";
        if (key.StartsWith(prefix, StringComparison.Ordinal))
        {
            int dot = key.IndexOf('.', prefix.Length);
            if (dot > prefix.Length && dot + 1 < key.Length)
            {
                parsed = new WorkItemMatcher.ProviderAccountKey(key[prefix.Length..dot], key[(dot + 1)..]);
                return true;
            }
        }

        parsed = default;
        return false;
    }

    private async Task<WorkLease?> TryFetchFromLaneAsync(
        WorkPriorityLane lane,
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        bool hasAdmissionSlot,
        CancellationToken ct)
    {
        INatsJSConsumer strictConsumer = await GetStrictHostConsumerAsync(worker.WorkerId, lane, ct).ConfigureAwait(false);
        INatsJSConsumer sharedConsumer = await GetLaneConsumerAsync(lane, ct).ConfigureAwait(false);
        List<CandidateMessage> eligible = [];
        List<INatsJSMsg<byte[]>> strictToNak = [];
        List<INatsJSMsg<byte[]>> sharedToNak = [];

        NatsJSFetchOpts fetchOpts = new()
        {
            MaxMsgs = FetchBatchSize,
            Expires = FetchExpires,
        };

        await FetchConsumerCandidatesAsync(strictConsumer, fetchOpts, worker, now, isStrictConsumer: true, eligible, strictToNak, ct)
            .ConfigureAwait(false);
        await FetchConsumerCandidatesAsync(sharedConsumer, fetchOpts, worker, now, isStrictConsumer: false, eligible, sharedToNak, ct)
            .ConfigureAwait(false);

        int selectedIndex = SelectBestCandidateIndex(eligible, now);
        for (int i = 0; i < eligible.Count; i++)
        {
            if (i != selectedIndex)
            {
                (eligible[i].IsStrictConsumer ? strictToNak : sharedToNak).Add(eligible[i].Message);
            }
        }

        await NakAndRefreshAsync(strictConsumer, strictToNak, ct).ConfigureAwait(false);
        await NakAndRefreshAsync(sharedConsumer, sharedToNak, ct).ConfigureAwait(false);

        if (selectedIndex < 0)
        {
            return null;
        }

        CandidateMessage selected = eligible[selectedIndex];
        if (selected.StreamSequence > 0)
        {
            await RecordLeaseAttemptCountAsync(selected.StreamSequence, selected.DeliveryAttempt, ct)
                .ConfigureAwait(false);
        }

        return CreateActiveLease(selected, worker.WorkerId, now, hasAdmissionSlot);
    }

    private async Task FetchConsumerCandidatesAsync(
        INatsJSConsumer consumer,
        NatsJSFetchOpts fetchOpts,
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        bool isStrictConsumer,
        List<CandidateMessage> eligible,
        List<INatsJSMsg<byte[]>> toNak,
        CancellationToken ct)
    {
        await foreach (NatsJSMsg<byte[]> msg in consumer
            .FetchNoWaitAsync(fetchOpts, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false))
        {
            await ClassifyFetchedMessageAsync(msg, worker, now, isStrictConsumer, eligible, toNak, ct).ConfigureAwait(false);
        }
    }

    private static async Task NakAndRefreshAsync(
        INatsJSConsumer consumer,
        List<INatsJSMsg<byte[]>> toNak,
        CancellationToken ct)
    {
        if (toNak.Count == 0)
        {
            return;
        }

        AckOpts nakOpts = new() { NakDelay = TimeSpan.Zero };
        Task[] nakTasks = new Task[toNak.Count];
        for (int i = 0; i < toNak.Count; i++)
        {
            nakTasks[i] = toNak[i].NakAsync(nakOpts, cancellationToken: ct).AsTask();
        }

        await Task.WhenAll(nakTasks).ConfigureAwait(false);
        // Synchronize with the JetStream consumer actor so immediate pulls see NAK'd items.
        await consumer.RefreshAsync(ct).ConfigureAwait(false);
    }

    private async Task ClassifyFetchedMessageAsync(
        NatsJSMsg<byte[]> msg,
        WorkerCapabilityAdvertisement worker,
        DateTimeOffset now,
        bool isStrictConsumer,
        List<CandidateMessage> eligible,
        List<INatsJSMsg<byte[]>> toNak,
        CancellationToken ct)
    {
        NatsWorkItemEnvelope? envelope = await TryDeserializeEnvelopeAsync(msg, ct).ConfigureAwait(false);
        if (envelope is null)
        {
            return;
        }

        // Check worker match locally before performing a KV round-trip for lease attempt count.
        WorkItemMatcher.WorkMatchResult matchResult = await _matcher
            .TryMatchWorkerAsync(envelope, worker, _quotaCache, now, ct)
            .ConfigureAwait(false);
        if (!matchResult.Matched)
        {
            toNak.Add(msg);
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

        eligible.Add(new CandidateMessage(
            msg,
            envelope,
            streamSeq,
            nextAttempt,
            matchResult.AssignedProvider,
            matchResult.WasAffinityFailover,
            isStrictConsumer));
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
        if (item.RoutingMode == RoutingMode.StrictHost && item.PreferredWorkerId is { } strictWorkerId)
        {
            return (_subjects.WorkQueueStrictHostSubject(strictWorkerId, item.Lane), true, null);
        }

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
        await _advisoryListener.RecordDeadLetterAsync(dlq, streamSeq, ct).ConfigureAwait(false);
        await msg.AckTerminateAsync(new AckOpts { TerminateReason = reason }, cancellationToken: ct)
            .ConfigureAwait(false);
        _onDeadLetter?.Invoke(dlq);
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

    private async Task<INatsJSConsumer> GetStrictHostConsumerAsync(
        WorkerId workerId,
        WorkPriorityLane lane,
        CancellationToken ct)
    {
        (WorkerId, WorkPriorityLane) key = (workerId, lane);
        if (_strictHostConsumers.TryGetValue(key, out INatsJSConsumer? existing))
        {
            return existing;
        }

        await _consumerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_strictHostConsumers.TryGetValue(key, out existing))
            {
                return existing;
            }

            string consumerName = $"fx_strict_{SubjectRegistry.SanitizeToken(workerId.Value)}_{SubjectRegistry.LaneToken(lane)}";
            ConsumerConfig config = new(consumerName)
            {
                DurableName = consumerName,
                FilterSubjects = [_subjects.WorkQueueStrictHostSubject(workerId, lane)],
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                AckWait = _options.DefaultAckWait,
                MaxDeliver = ServerMaxDeliver,
            };

            INatsJSConsumer consumer = await _provisioner.JetStream
                .CreateOrUpdateConsumerAsync(_subjects.WorkQueueStream, config, ct)
                .ConfigureAwait(false);
            _strictHostConsumers[key] = consumer;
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
        NatsResult<NatsKVEntry<ReadOnlyMemory<byte>>> entry = await NatsKvCasHelper
            .TryReadRawEntryAsync(meta, LeaseAttemptKey(streamSeq), ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value.Length < 4)
        {
            return 0;
        }

        return BinaryPrimitives.ReadInt32LittleEndian(entry.Value.Value.Span);
    }

    private async Task RecordLeaseAttemptCountAsync(ulong streamSeq, int attempt, CancellationToken ct)
    {
        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        ReadOnlyMemory<byte> payload;
        if ((uint)(attempt - 1) < (uint)SmallAttemptBytes.Length)
        {
            payload = SmallAttemptBytes[attempt - 1];
        }
        else
        {
            byte[] buffer = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, attempt);
            payload = buffer;
        }

        await meta.PutAsync(LeaseAttemptKey(streamSeq), payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct)
            .ConfigureAwait(false);
    }

    private static ReadOnlyMemory<byte>[] CreateSmallAttemptBytes()
    {
        ReadOnlyMemory<byte>[] table = new ReadOnlyMemory<byte>[16];
        for (int i = 0; i < table.Length; i++)
        {
            byte[] buffer = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, i + 1);
            table[i] = buffer;
        }

        return table;
    }

    private Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct) =>
        _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct);

    private void ReleaseAdmissionSlot(ActiveLeaseState state)
    {
        if (state.TryReleaseAdmissionSlot())
        {
            _admissionController?.ReleaseProcessSlot();
        }
    }

    private static int SelectBestCandidateIndex(List<CandidateMessage> eligible, DateTimeOffset now)
    {
        int bestIndex = -1;
        for (int i = 0; i < eligible.Count; i++)
        {
            if (bestIndex < 0 || ComparePriority(eligible[i], eligible[bestIndex], now) < 0)
            {
                bestIndex = i;
            }
        }

        return bestIndex;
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

        if (item.RoutingMode == RoutingMode.StrictHost
            && (item.PreferredWorkerId is not { } w || string.IsNullOrWhiteSpace(w.Value)))
        {
            throw new ArgumentException("Work item PreferredWorkerId is required when RoutingMode is StrictHost.", nameof(item));
        }
    }

    private static string MemoKey(string idempotencyKey) =>
        string.Concat("memo.", SubjectRegistry.SanitizeToken(idempotencyKey));

    private static string ItemMetaKey(ulong streamSeq) =>
        string.Create(CultureInfo.InvariantCulture, $"fxitem.{streamSeq}");

    private static string LeaseAttemptKey(ulong streamSeq) =>
        string.Create(CultureInfo.InvariantCulture, $"fxlease.{streamSeq}");

    private static string QuotaKey(string provider, string accountId) =>
        string.Concat("quota.", SubjectRegistry.SanitizeToken(provider), ".", SubjectRegistry.SanitizeToken(accountId));

    private readonly record struct CandidateMessage(
        INatsJSMsg<byte[]> Message,
        NatsWorkItemEnvelope Envelope,
        ulong StreamSequence,
        int DeliveryAttempt,
        AgentProviderId? AssignedProvider,
        bool WasAffinityFailover,
        bool IsStrictConsumer);
}
