using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Collaboration;

/// <summary>
/// Distributed NATS JetStream implementation of <see cref="ICollaborationBusHandler"/> providing:
/// durable <c>&lt;P&gt;_INBOX</c> delivery, coalesced <c>p0</c> wake work items keyed by
/// <c>wake:{sid}:cursor:{lastAckedSeq}</c>, explicit batch-drain acknowledging only after the caller
/// confirms durable <see cref="SendAdmittedEvent"/> persistence, and volatile <c>&lt;p&gt;.status.&lt;runId&gt;.&lt;sid&gt;</c>
/// status broadcasts.
/// </summary>
public sealed class NatsCollaborationBusHandler : ICollaborationBusHandler, IDisposable
{
    private const int DefaultDrainBatchSize = 64;
    private static readonly TimeSpan DefaultFetchExpires = TimeSpan.FromSeconds(1);

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IWorkQueue _workQueue;
    private readonly IAgentSerializer _serializer;
    private readonly RunId? _defaultRunId;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxHops;
    private readonly TimeSpan _ackWait;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, PendingInboxMessage>> _pendingBySession =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, INatsJSConsumer> _consumers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _consumerGate = new(1, 1);
    private INatsKVStore? _metaStore;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsCollaborationBusHandler"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection used for volatile status broadcasts.</param>
    /// <param name="provisioner">Fabric provisioner providing JetStream and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="workQueue">Distributed work queue receiving coalesced <c>p0</c> inbox wake items.</param>
    /// <param name="serializer">AOT-safe serializer backed by <c>NatsJsonContext</c>.</param>
    /// <param name="defaultRunId">Optional default run identifier applied to status broadcasts and wake items.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="maxHops">Maximum hop budget reported on routed messages (must be positive).</param>
    /// <param name="ackWait">Optional consumer ack wait duration for inbox pull leases.</param>
    public NatsCollaborationBusHandler(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IWorkQueue workQueue,
        IAgentSerializer serializer,
        RunId? defaultRunId = null,
        TimeProvider? timeProvider = null,
        int maxHops = 6,
        TimeSpan? ackWait = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(workQueue);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);

        _connection = connection;
        _provisioner = provisioner;
        _subjects = subjects;
        _workQueue = workQueue;
        _serializer = serializer;
        _defaultRunId = defaultRunId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxHops = maxHops;
        _ackWait = ackWait ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>Returns the deterministic coalesced wake idempotency key for a session cursor.</summary>
    /// <param name="targetSessionId">Recipient session identifier.</param>
    /// <param name="lastAckedSeq">Last durably acknowledged inbox stream sequence.</param>
    /// <returns>The wake idempotency key (<c>wake:{sid}:cursor:{lastAckedSeq}</c>).</returns>
    public static string BuildWakeIdempotencyKey(SessionId targetSessionId, ulong lastAckedSeq) =>
        $"wake:{targetSessionId.Value}:cursor:{lastAckedSeq}";

    /// <inheritdoc />
    public async Task<CollaborationMessageResult> SendMessageAsync(
        SessionId fromSession,
        string recipient,
        string content,
        bool urgent,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentNullException.ThrowIfNull(content);

        SessionId targetSessionId = new(recipient);
        string lane = urgent ? "p0" : "p1";
        string messageId = string.Concat("msg-", Guid.NewGuid().ToString("N"));
        const int hopCount = 1;
        int hopRemaining = Math.Max(0, _maxHops - hopCount);
        DateTimeOffset sentAt = _timeProvider.GetUtcNow();

        NatsInboxMessage envelope = new(
            messageId,
            fromSession.Value,
            recipient,
            content,
            urgent,
            hopCount,
            hopRemaining,
            sentAt,
            _defaultRunId?.Value);

        ReadOnlyMemory<byte> payload = _serializer.Serialize(envelope);
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, messageId);
        string subject = _subjects.InboxSubject(targetSessionId, lane);

        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                subject,
                payload,
                NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                new NatsJSPubOpts { MsgId = messageId },
                headers,
                ct)
            .ConfigureAwait(false);
        ack.EnsureSuccess();

        await EnqueueCoalescedWakeAsync(fromSession, targetSessionId, messageId, urgent, ct).ConfigureAwait(false);
        return new CollaborationMessageResult("delivered", messageId, hopRemaining);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<InboxMessageItem>> ReadInboxAsync(
        SessionId sessionId,
        CancellationToken ct = default) =>
        ReadInboxBatchAsync(sessionId, DefaultDrainBatchSize, ct);

    /// <summary>
    /// Fetches up to <paramref name="maxBatch"/> unread messages from <c>&lt;P&gt;_INBOX</c>
    /// without acknowledging them. Call <see cref="ConfirmInboxAdmittedAsync"/> only after the
    /// durable <see cref="SendAdmittedEvent"/> has been persisted, or
    /// <see cref="ReleaseUnadmittedInboxAsync"/> to trigger immediate redelivery.
    /// </summary>
    /// <param name="sessionId">Recipient session identifier.</param>
    /// <param name="maxBatch">Maximum number of messages to drain in this batch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Unread inbox messages ordered urgent-first, then ascending stream sequence.</returns>
    public async Task<IReadOnlyList<InboxMessageItem>> ReadInboxBatchAsync(
        SessionId sessionId,
        int maxBatch = DefaultDrainBatchSize,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatch);

        INatsJSConsumer consumer = await GetOrCreateInboxConsumerAsync(sessionId, ct).ConfigureAwait(false);
        List<PendingInboxMessage> fetched = [];

        NatsJSFetchOpts fetchOpts = new()
        {
            MaxMsgs = maxBatch,
            Expires = DefaultFetchExpires,
        };

        await foreach (NatsJSMsg<byte[]> msg in consumer
            .FetchNoWaitAsync(fetchOpts, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false))
        {
            if (msg.Data is not { Length: > 0 } bytes)
            {
                await msg.AckTerminateAsync(
                    new AckOpts { TerminateReason = "Empty inbox message payload." },
                    cancellationToken: ct).ConfigureAwait(false);
                continue;
            }

            NatsInboxMessage envelope = _serializer.Deserialize<NatsInboxMessage>(bytes);
            ulong streamSeq = msg.Metadata?.Sequence.Stream ?? 0UL;
            PendingInboxMessage pending = new(envelope, msg, streamSeq);
            fetched.Add(pending);
        }

        if (fetched.Count == 0)
        {
            return [];
        }

        return RecordAndMapInboxBatch(sessionId, fetched);
    }

    /// <summary>
    /// Acknowledges drained inbox messages and advances the monotonic <c>inbox-cursor.&lt;sid&gt;</c>
    /// only after the caller confirms durable persistence of <paramref name="admittedEvent"/>.
    /// </summary>
    /// <param name="sessionId">Recipient session identifier.</param>
    /// <param name="messageIds">Identifiers of drained messages covered by <paramref name="admittedEvent"/>.</param>
    /// <param name="admittedEvent">Durable <see cref="SendAdmittedEvent"/> confirming admission.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of messages acknowledged.</returns>
    public async Task<int> ConfirmInboxAdmittedAsync(
        SessionId sessionId,
        IReadOnlyCollection<string> messageIds,
        SendAdmittedEvent admittedEvent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        ArgumentNullException.ThrowIfNull(admittedEvent);
        if (string.IsNullOrWhiteSpace(admittedEvent.SendKey))
        {
            throw new ArgumentException("SendKey must not be empty or whitespace.", nameof(admittedEvent));
        }

        if (!_pendingBySession.TryGetValue(sessionId.Value, out ConcurrentDictionary<string, PendingInboxMessage>? pendingMap))
        {
            return 0;
        }

        int ackedCount = 0;
        ulong maxAckedSeq = 0;

        foreach (string messageId in messageIds)
        {
            if (!pendingMap.TryRemove(messageId, out PendingInboxMessage? pending))
            {
                continue;
            }

            await pending.Message.AckAsync(new AckOpts { DoubleAck = true }, cancellationToken: ct)
                .ConfigureAwait(false);
            ackedCount++;
            if (pending.StreamSequence > maxAckedSeq)
            {
                maxAckedSeq = pending.StreamSequence;
            }
        }

        if (maxAckedSeq > 0)
        {
            await AdvanceCursorAsync(sessionId, maxAckedSeq, ct).ConfigureAwait(false);
        }

        return ackedCount;
    }

    /// <summary>
    /// Releases previously drained but unadmitted messages via NAK so JetStream redelivers them.
    /// </summary>
    /// <param name="sessionId">Recipient session identifier.</param>
    /// <param name="messageIds">Message identifiers to release.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of messages negatively acknowledged.</returns>
    public async Task<int> ReleaseUnadmittedInboxAsync(
        SessionId sessionId,
        IReadOnlyCollection<string> messageIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);

        if (!_pendingBySession.TryGetValue(sessionId.Value, out ConcurrentDictionary<string, PendingInboxMessage>? pendingMap))
        {
            return 0;
        }

        int nackedCount = 0;
        foreach (string messageId in messageIds)
        {
            if (!pendingMap.TryRemove(messageId, out PendingInboxMessage? pending))
            {
                continue;
            }

            await pending.Message.NakAsync(cancellationToken: ct).ConfigureAwait(false);
            nackedCount++;
        }

        if (nackedCount > 0 && _consumers.TryGetValue(sessionId.Value, out INatsJSConsumer? consumer))
        {
            await consumer.RefreshAsync(ct).ConfigureAwait(false);
        }

        return nackedCount;
    }

    /// <inheritdoc />
    public async Task<BroadcastStatusResult> BroadcastStatusAsync(
        SessionId sessionId,
        string status,
        string summary,
        int? progressPct = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        ArgumentNullException.ThrowIfNull(summary);

        if (progressPct is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(progressPct), progressPct, "Progress percentage must be between 0 and 100.");
        }

        RunId runId = _defaultRunId ?? new RunId(sessionId.Value);
        DateTimeOffset publishedAt = _timeProvider.GetUtcNow();
        NatsStatusBroadcast broadcast = new(sessionId.Value, runId.Value, status, summary, progressPct, publishedAt);
        ReadOnlyMemory<byte> payload = _serializer.Serialize(broadcast);
        string subject = _subjects.AgentStatusSubject(runId, sessionId);

        await _connection
            .PublishAsync(
                subject,
                payload,
                serializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                cancellationToken: ct)
            .ConfigureAwait(false);

        return new BroadcastStatusResult(status, publishedAt);
    }

    /// <summary>
    /// Reads the last durably acknowledged inbox stream sequence cursor for <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The last acknowledged stream sequence, or <c>0</c> if none recorded.</returns>
    public async Task<ulong> GetLastAckedSequenceAsync(SessionId sessionId, CancellationToken ct = default)
    {
        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        NatsResult<NatsKVEntry<byte[]>> entry = await store
            .TryGetEntryAsync(CursorKey(sessionId), revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: >= 8 } bytes)
        {
            return 0UL;
        }

        return BinaryPrimitives.ReadUInt64BigEndian(bytes);
    }

    /// <inheritdoc />
    public void Dispose() => _consumerGate.Dispose();

    private List<InboxMessageItem> RecordAndMapInboxBatch(SessionId sessionId, List<PendingInboxMessage> fetched)
    {
        ConcurrentDictionary<string, PendingInboxMessage> sessionPending = _pendingBySession.GetOrAdd(
            sessionId.Value,
            static _ => new ConcurrentDictionary<string, PendingInboxMessage>(StringComparer.Ordinal));

        foreach (PendingInboxMessage pending in fetched)
        {
            sessionPending[pending.Envelope.MessageId] = pending;
        }

        fetched.Sort(static (left, right) =>
        {
            int urgencyOrder = right.Envelope.Urgent.CompareTo(left.Envelope.Urgent);
            return urgencyOrder != 0 ? urgencyOrder : left.StreamSequence.CompareTo(right.StreamSequence);
        });

        List<InboxMessageItem> result = new(fetched.Count);
        foreach (PendingInboxMessage pending in fetched)
        {
            NatsInboxMessage env = pending.Envelope;
            result.Add(new InboxMessageItem(env.MessageId, env.FromSessionId, env.SentAtUtc, env.HopCount, env.Content));
        }

        return result;
    }

    private async Task EnqueueCoalescedWakeAsync(
        SessionId fromSession,
        SessionId targetSessionId,
        string triggerMessageId,
        bool urgent,
        CancellationToken ct)
    {
        ulong lastAckedSeq = await GetLastAckedSequenceAsync(targetSessionId, ct).ConfigureAwait(false);
        string wakeKey = BuildWakeIdempotencyKey(targetSessionId, lastAckedSeq);

        WorkItem wakeItem = new()
        {
            Id = wakeKey,
            IdempotencyKey = wakeKey,
            RootRunId = _defaultRunId ?? new RunId(fromSession.Value),
            Lane = WorkPriorityLane.P0Interactive,
            PayloadType = "inbox_wake",
            PayloadJson = BuildWakePayloadJson(targetSessionId, lastAckedSeq, triggerMessageId, urgent),
        };

        _ = await _workQueue.EnqueueAsync(wakeItem, ct).ConfigureAwait(false);
    }

    private async Task AdvanceCursorAsync(SessionId sessionId, ulong candidateSeq, CancellationToken ct)
    {
        ulong existing = await GetLastAckedSequenceAsync(sessionId, ct).ConfigureAwait(false);
        if (candidateSeq <= existing)
        {
            return;
        }

        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, candidateSeq);
        await store.PutAsync(CursorKey(sessionId), bytes, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);
    }

    private async Task<INatsJSConsumer> GetOrCreateInboxConsumerAsync(SessionId sessionId, CancellationToken ct)
    {
        if (_consumers.TryGetValue(sessionId.Value, out INatsJSConsumer? existing))
        {
            return existing;
        }

        await _consumerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_consumers.TryGetValue(sessionId.Value, out existing))
            {
                return existing;
            }

            string consumerName = $"inbox_{SubjectRegistry.SanitizeToken(sessionId.Value)}";
            ConsumerConfig config = new(consumerName)
            {
                DurableName = consumerName,
                FilterSubject = _subjects.InboxSessionWildcard(sessionId),
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                DeliverPolicy = ConsumerConfigDeliverPolicy.All,
                AckWait = _ackWait,
            };

            INatsJSConsumer consumer = await _provisioner.JetStream
                .CreateOrUpdateConsumerAsync(_subjects.InboxStream, config, ct)
                .ConfigureAwait(false);
            _consumers[sessionId.Value] = consumer;
            return consumer;
        }
        finally
        {
            _consumerGate.Release();
        }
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

    private static string CursorKey(SessionId sessionId) =>
        string.Concat("inbox-cursor.", SubjectRegistry.SanitizeToken(sessionId.Value));

    private static string BuildWakePayloadJson(
        SessionId targetSessionId,
        ulong lastAckedSeq,
        string triggerMessageId,
        bool urgent)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("lastAckedSeq"u8, lastAckedSeq);
            writer.WriteString("sessionId"u8, targetSessionId.Value);
            writer.WriteString("triggerMessageId"u8, triggerMessageId);
            writer.WriteBoolean("urgent"u8, urgent);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private sealed record PendingInboxMessage(
        NatsInboxMessage Envelope,
        INatsJSMsg<byte[]> Message,
        ulong StreamSequence);
}
