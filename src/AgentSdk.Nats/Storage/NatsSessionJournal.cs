using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Session.Storage;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// JetStream-backed <see cref="ISessionJournal"/> storing all sessions in the consolidated
/// <c>&lt;P&gt;_EVENTS</c> stream partitioned by <c>&lt;p&gt;.ev.&lt;sid&gt;</c> with per-session
/// contiguous logical sequences, <c>ExpectedLastSubjectSequence</c> CAS, atomic turn batches,
/// consumer-free DirectGet reads, and deterministic lost-ack recovery.
/// </summary>
public sealed class NatsSessionJournal : ISessionJournal
{
    private const int StreamNotFoundHttpCode = 404;
    private const int MaxUncheckedAppendRetries = 8;

    private const string SessionSequenceHeader = "X-AgentSdk-Session-Seq";
    private const string NatsSequenceHeader = "Nats-Sequence";
    private const string NatsExpectedLastSubjectSeqHeader = "Nats-Expected-Last-Subject-Sequence";
    private const string NatsBatchIdHeader = "Nats-Batch-Id";
    private const string NatsBatchSeqHeader = "Nats-Batch-Sequence";
    private const string NatsBatchCommitHeader = "Nats-Batch-Commit";

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, CursorHint> _cursorHints = new(StringComparer.Ordinal);
    private Task<INatsJSStream>? _eventsStreamTask;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsSessionJournal"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="provisioner">Fabric provisioner owning JetStream context and stream specs.</param>
    /// <param name="subjects">Subject and stream naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for <see cref="AgentEvent"/> payloads.</param>
    /// <param name="timeProvider">Optional time provider for timestamps.</param>
    public NatsSessionJournal(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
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
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<AgentEvent> AppendAsync(
        AgentEvent evt,
        ulong? expectedLastSequence = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        INatsJSStream stream = await EnsureEventsStreamAsync(ct).ConfigureAwait(false);
        string subject = _subjects.SessionEventSubject(evt.SessionId);
        string msgId = BuildMessageId(evt);

        if (expectedLastSequence.HasValue)
        {
            return await AppendCheckedAsync(stream, subject, evt, msgId, expectedLastSequence.Value, ct)
                .ConfigureAwait(false);
        }

        return await AppendUncheckedWithRetryAsync(stream, subject, evt, msgId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically commits a contiguous batch of events for <paramref name="sessionId"/> to the
    /// consolidated <c>&lt;P&gt;_EVENTS</c> stream using JetStream atomic batch publishing.
    /// </summary>
    /// <param name="sessionId">Target session identifier shared by every event in the batch.</param>
    /// <param name="events">Ordered events to commit atomically.</param>
    /// <param name="expectedLastSequence">Optional expected current logical sequence for CAS.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persisted events stamped with contiguous per-session logical sequences.</returns>
    public async Task<IReadOnlyList<AgentEvent>> AppendBatchAsync(
        SessionId sessionId,
        IReadOnlyList<AgentEvent> events,
        ulong? expectedLastSequence = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return [];
        }

        ValidateBatchSession(sessionId, events);
        if (events.Count == 1)
        {
            AgentEvent single = await AppendAsync(events[0], expectedLastSequence, ct).ConfigureAwait(false);
            return [single];
        }

        INatsJSStream stream = await EnsureEventsStreamAsync(ct).ConfigureAwait(false);
        string subject = _subjects.SessionEventSubject(sessionId);
        SubjectHead head = await GetLastSubjectEntryAsync(stream, subject, ct).ConfigureAwait(false);

        if (expectedLastSequence.HasValue && head.LogicalSeq != expectedLastSequence.Value)
        {
            throw new SessionConflictException(
                sessionId,
                $"Expected last sequence {expectedLastSequence.Value} for session '{sessionId.Value}', " +
                $"but subject head is at {head.LogicalSeq}.");
        }

        ulong baseLogicalSeq = expectedLastSequence ?? head.LogicalSeq;
        List<AgentEvent> stamped = StampBatch(events, baseLogicalSeq);
        await PublishAtomicBatchAsync(sessionId, subject, stamped, head.StreamSeq, ct).ConfigureAwait(false);
        return stamped;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentEvent>> ReadRangeAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        int maxCount = 1000,
        CancellationToken ct = default)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        INatsJSStream? stream = await TryGetEventsStreamAsync(ct).ConfigureAwait(false);
        if (stream is null)
        {
            return [];
        }

        string subject = _subjects.SessionEventSubject(sessionId);
        if (stream.Info.Config.AllowDirect)
        {
            ulong startStreamSeq = await ResolveStartStreamSeqAsync(stream, sessionId, subject, afterSequence, ct)
                .ConfigureAwait(false);
            return await ReadRangeDirectAsync(stream, sessionId, subject, startStreamSeq, afterSequence, maxCount, ct)
                .ConfigureAwait(false);
        }

        return await ReadRangeViaConsumerAsync(stream, subject, afterSequence, maxCount, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ulong> GetLastSequenceAsync(SessionId sessionId, CancellationToken ct = default)
    {
        INatsJSStream? stream = await TryGetEventsStreamAsync(ct).ConfigureAwait(false);
        if (stream is null)
        {
            return 0;
        }

        string subject = _subjects.SessionEventSubject(sessionId);
        SubjectHead head = await GetLastSubjectEntryAsync(stream, subject, ct).ConfigureAwait(false);
        return head.LogicalSeq;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> WatchAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        INatsJSStream stream = await EnsureEventsStreamAsync(ct).ConfigureAwait(false);
        string subject = _subjects.SessionEventSubject(sessionId);
        NatsJSOrderedConsumerOpts opts = await BuildWatchOptionsAsync(stream, subject, afterSequence, ct)
            .ConfigureAwait(false);

        INatsJSConsumer consumer = await _provisioner.JetStream
            .CreateOrderedConsumerAsync(_subjects.EventsStream, opts, ct)
            .ConfigureAwait(false);

        await foreach (INatsJSMsg<byte[]> msg in consumer
            .ConsumeAsync(NatsRawSerializer<byte[]>.Default, opts: null, ct)
            .ConfigureAwait(false))
        {
            if (msg.Data is null)
            {
                continue;
            }

            AgentEvent deserialized = _serializer.Deserialize<AgentEvent>(msg.Data);
            ulong logicalSeq = TryReadUlongHeader(msg.Headers, SessionSequenceHeader)
                ?? (deserialized.Sequence > 0 ? deserialized.Sequence : msg.Metadata?.Sequence.Stream ?? 0);

            if (logicalSeq <= afterSequence)
            {
                continue;
            }

            yield return deserialized with { Sequence = logicalSeq };
        }
    }

    /// <summary>Gets the underlying NATS connection associated with this journal.</summary>
    internal INatsConnection Connection => _connection;

    private async Task<AgentEvent> AppendCheckedAsync(
        INatsJSStream stream,
        string subject,
        AgentEvent evt,
        string msgId,
        ulong expectedLastSequence,
        CancellationToken ct)
    {
        if (_cursorHints.TryGetValue(evt.SessionId.Value, out CursorHint hint)
            && hint.LogicalSeq == expectedLastSequence)
        {
            return await PublishSingleWithCasAsync(
                stream,
                subject,
                evt,
                msgId,
                expectedLastSequence + 1,
                expectedLastSequence,
                hint.StreamSeq,
                allowStaleHintRetry: true,
                ct).ConfigureAwait(false);
        }

        SubjectHead head = await GetLastSubjectEntryAsync(stream, subject, ct).ConfigureAwait(false);
        if (head.LogicalSeq != expectedLastSequence)
        {
            return await RecoverLostAckOrThrowAsync(
                stream,
                subject,
                evt,
                expectedLastSequence,
                msgId,
                $"subject head is at {head.LogicalSeq}",
                allowStaleHintRetry: false,
                ct).ConfigureAwait(false);
        }

        ulong nextLogicalSeq = expectedLastSequence + 1;
        return await PublishSingleWithCasAsync(
            stream,
            subject,
            evt,
            msgId,
            nextLogicalSeq,
            expectedLastSequence,
            head.StreamSeq,
            allowStaleHintRetry: false,
            ct).ConfigureAwait(false);
    }

    private async Task<AgentEvent> AppendUncheckedWithRetryAsync(
        INatsJSStream stream,
        string subject,
        AgentEvent evt,
        string msgId,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < MaxUncheckedAppendRetries; attempt++)
        {
            SubjectHead head = await GetLastSubjectEntryAsync(stream, subject, ct).ConfigureAwait(false);
            ulong nextLogicalSeq = head.LogicalSeq + 1;
            try
            {
                return await PublishSingleWithCasAsync(
                    stream,
                    subject,
                    evt,
                    msgId,
                    nextLogicalSeq,
                    head.LogicalSeq,
                    head.StreamSeq,
                    allowStaleHintRetry: false,
                    ct).ConfigureAwait(false);
            }
            catch (SessionConflictException) when (attempt + 1 < MaxUncheckedAppendRetries)
            {
                // Concurrent unguarded writer won the slot; refresh head and retry.
            }
        }

        throw new FabricUnavailableException(
            $"Exceeded {MaxUncheckedAppendRetries} CAS retries appending to session '{evt.SessionId.Value}'.");
    }

    private async Task<AgentEvent> PublishSingleWithCasAsync(
        INatsJSStream stream,
        string subject,
        AgentEvent evt,
        string msgId,
        ulong nextLogicalSeq,
        ulong expectedLogicalSeq,
        ulong expectedLastStreamSeq,
        bool allowStaleHintRetry,
        CancellationToken ct)
    {
        DateTimeOffset timestamp = ResolveTimestamp(evt);
        AgentEvent stamped = evt with { Sequence = nextLogicalSeq, PublishedAtUtc = timestamp };
        NatsHeaders headers = CreateEventHeaders(msgId, nextLogicalSeq);
        NatsJSPubOpts opts = new()
        {
            MsgId = msgId,
            ExpectedLastSubjectSequence = expectedLastStreamSeq,
        };

        try
        {
            return await PublishSingleRequestAsync(
                stream,
                subject,
                evt,
                msgId,
                stamped,
                nextLogicalSeq,
                expectedLogicalSeq,
                opts,
                headers,
                allowStaleHintRetry,
                ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (NatsKvCasHelper.IsWrongLastSequence(ex.Error.ErrCode, ex.Message))
        {
            return await RecoverLostAckOrThrowAsync(
                stream,
                subject,
                evt,
                expectedLogicalSeq,
                msgId,
                ex.Message,
                allowStaleHintRetry,
                ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"JetStream append failed for session '{evt.SessionId.Value}': {ex.Message}",
                ex);
        }
    }

    private async Task<AgentEvent> PublishSingleRequestAsync(
        INatsJSStream stream,
        string subject,
        AgentEvent evt,
        string msgId,
        AgentEvent stamped,
        ulong nextLogicalSeq,
        ulong expectedLogicalSeq,
        NatsJSPubOpts opts,
        NatsHeaders headers,
        bool allowStaleHintRetry,
        CancellationToken ct)
    {
        ReadOnlyMemory<byte> payload = _serializer.Serialize(stamped);
        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(subject, payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts, headers, ct)
            .ConfigureAwait(false);

        if (ack.Error is not null)
        {
            if (NatsKvCasHelper.IsWrongLastSequence(ack.Error.ErrCode, ack.Error.Description))
            {
                return await RecoverLostAckOrThrowAsync(
                    stream,
                    subject,
                    evt,
                    expectedLogicalSeq,
                    msgId,
                    ack.Error.Description ?? "wrong last sequence",
                    allowStaleHintRetry,
                    ct).ConfigureAwait(false);
            }

            throw new FabricUnavailableException(
                $"JetStream rejected append for session '{evt.SessionId.Value}': " +
                $"{ack.Error.Description ?? $"errCode {ack.Error.ErrCode}"}.");
        }

        if (ack.Duplicate)
        {
            return await ReadDuplicateLandedEventAsync(stream, evt, ack.Seq, expectedLogicalSeq, ct).ConfigureAwait(false);
        }

        if (ack.Seq > 0)
        {
            _cursorHints[evt.SessionId.Value] = new CursorHint(nextLogicalSeq, ack.Seq);
        }

        return stamped;
    }

    private async Task<AgentEvent> ReadDuplicateLandedEventAsync(
        INatsJSStream stream,
        AgentEvent fallbackEvent,
        ulong duplicateStreamSeq,
        ulong expectedLogicalSeq,
        CancellationToken ct)
    {
        if (duplicateStreamSeq > 0 && stream.Info.Config.AllowDirect)
        {
            NatsMsg<byte[]> existing = await stream
                .GetDirectAsync(new StreamMsgGetRequest { Seq = duplicateStreamSeq }, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            if (existing.Headers?.Code is null or < 400 && existing.Data is { Length: > 0 } data)
            {
                AgentEvent landed = _serializer.Deserialize<AgentEvent>(data);
                ulong landedLogicalSeq = TryReadUlongHeader(existing.Headers, SessionSequenceHeader)
                    ?? (landed.Sequence > 0 ? landed.Sequence : Math.Max(1UL, expectedLogicalSeq));
                return landed with { Sequence = landedLogicalSeq };
            }
        }

        return fallbackEvent with { Sequence = expectedLogicalSeq > 0 ? expectedLogicalSeq : 1UL };
    }

    private async Task PublishAtomicBatchAsync(
        SessionId sessionId,
        string subject,
        List<AgentEvent> stamped,
        ulong expectedLastStreamSeq,
        CancellationToken ct)
    {
        string batchId = Guid.NewGuid().ToString("N");

        for (int i = 0; i < stamped.Count - 1; i++)
        {
            AgentEvent item = stamped[i];
            string msgId = BuildMessageId(item);
            ReadOnlyMemory<byte> payload = _serializer.Serialize(item);
            NatsHeaders headers = CreateEventHeaders(msgId, item.Sequence);
            headers[NatsBatchIdHeader] = batchId;
            headers[NatsBatchSeqHeader] = (i + 1).ToString(CultureInfo.InvariantCulture);
            if (i == 0)
            {
                headers[NatsExpectedLastSubjectSeqHeader] = expectedLastStreamSeq.ToString(CultureInfo.InvariantCulture);
            }

            await _connection
                .PublishAsync(subject, payload, headers, serializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default, cancellationToken: ct)
                .ConfigureAwait(false);
        }

        AgentEvent lastItem = stamped[^1];
        string lastMsgId = BuildMessageId(lastItem);
        ReadOnlyMemory<byte> lastPayload = _serializer.Serialize(lastItem);
        NatsHeaders lastHeaders = CreateEventHeaders(lastMsgId, lastItem.Sequence);
        lastHeaders[NatsBatchIdHeader] = batchId;
        lastHeaders[NatsBatchSeqHeader] = stamped.Count.ToString(CultureInfo.InvariantCulture);
        lastHeaders[NatsBatchCommitHeader] = "1";

        await CommitAtomicBatchMessageAsync(sessionId, subject, lastPayload, lastHeaders, lastItem.Sequence, ct)
            .ConfigureAwait(false);
    }

    private async Task CommitAtomicBatchMessageAsync(
        SessionId sessionId,
        string subject,
        ReadOnlyMemory<byte> payload,
        NatsHeaders headers,
        ulong finalLogicalSeq,
        CancellationToken ct)
    {
        try
        {
            PubAckResponse ack = await _provisioner.JetStream
                .PublishAsync(subject, payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, headers, ct)
                .ConfigureAwait(false);

            if (ack.Error is not null)
            {
                string desc = ack.Error.Description ?? $"errCode {ack.Error.ErrCode}";
                if (NatsKvCasHelper.IsWrongLastSequence(ack.Error.ErrCode, desc)
                    || desc.Contains("batch", StringComparison.OrdinalIgnoreCase))
                {
                    throw new SessionConflictException(
                        sessionId,
                        $"Atomic batch append conflicted for session '{sessionId.Value}': {desc}");
                }

                throw new FabricUnavailableException(
                    $"JetStream rejected atomic batch append for session '{sessionId.Value}': {desc}.");
            }

            if (ack.Seq > 0)
            {
                _cursorHints[sessionId.Value] = new CursorHint(finalLogicalSeq, ack.Seq);
            }
        }
        catch (NatsJSApiException ex) when (NatsKvCasHelper.IsWrongLastSequence(ex.Error.ErrCode, ex.Message)
            || ex.Message.Contains("batch", StringComparison.OrdinalIgnoreCase))
        {
            throw new SessionConflictException(
                sessionId,
                $"Atomic batch append conflicted for session '{sessionId.Value}': {ex.Message}");
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"JetStream atomic batch append failed for session '{sessionId.Value}': {ex.Message}",
                ex);
        }
    }

    private async Task<IReadOnlyList<AgentEvent>> ReadRangeDirectAsync(
        INatsJSStream stream,
        SessionId sessionId,
        string subject,
        ulong startStreamSeq,
        ulong afterSequence,
        int maxCount,
        CancellationToken ct)
    {
        List<AgentEvent> results = [];
        ulong nextStreamSeq = startStreamSeq;

        while (results.Count < maxCount)
        {
            ct.ThrowIfCancellationRequested();
            NatsMsg<byte[]> msg = await stream.GetDirectAsync(
                new StreamMsgGetRequest { Seq = nextStreamSeq, NextBySubj = subject },
                NatsRawSerializer<byte[]>.Default,
                ct).ConfigureAwait(false);

            if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is null)
            {
                break;
            }

            if (msg.Headers?.Code is >= 400)
            {
                throw new FabricUnavailableException(
                    $"JetStream DirectGet failed for session '{sessionId.Value}' at stream sequence {nextStreamSeq}: " +
                    $"{msg.Headers.Code} {msg.Headers.MessageText}.");
            }

            ulong streamSeq = TryReadUlongHeader(msg.Headers, NatsSequenceHeader) ?? nextStreamSeq;
            AgentEvent deserialized = _serializer.Deserialize<AgentEvent>(msg.Data);
            ulong logicalSeq = TryReadUlongHeader(msg.Headers, SessionSequenceHeader)
                ?? (deserialized.Sequence > 0 ? deserialized.Sequence : streamSeq);

            nextStreamSeq = streamSeq + 1;
            if (logicalSeq <= afterSequence)
            {
                continue;
            }

            results.Add(deserialized with { Sequence = logicalSeq });
            _cursorHints[sessionId.Value] = new CursorHint(logicalSeq, streamSeq);
        }

        return results;
    }

    private async Task<IReadOnlyList<AgentEvent>> ReadRangeViaConsumerAsync(
        INatsJSStream stream,
        string subject,
        ulong afterSequence,
        int maxCount,
        CancellationToken ct)
    {
        string consumerName = $"read-{Guid.NewGuid():N}";
        ConsumerConfig config = new(consumerName)
        {
            FilterSubjects = [subject],
            DeliverPolicy = ConsumerConfigDeliverPolicy.All,
            AckPolicy = ConsumerConfigAckPolicy.None,
            InactiveThreshold = TimeSpan.FromSeconds(10),
        };

        INatsJSConsumer consumer = await stream.CreateOrUpdateConsumerAsync(config, ct).ConfigureAwait(false);
        try
        {
            List<AgentEvent> results = [];
            await foreach (INatsJSMsg<byte[]> msg in consumer
                .FetchNoWaitAsync(new NatsJSFetchOpts { MaxMsgs = maxCount }, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false))
            {
                if (msg.Data is null)
                {
                    continue;
                }

                AgentEvent deserialized = _serializer.Deserialize<AgentEvent>(msg.Data);
                ulong logicalSeq = TryReadUlongHeader(msg.Headers, SessionSequenceHeader)
                    ?? (deserialized.Sequence > 0 ? deserialized.Sequence : msg.Metadata?.Sequence.Stream ?? 0);
                if (logicalSeq > afterSequence)
                {
                    results.Add(deserialized with { Sequence = logicalSeq });
                }
            }

            return results;
        }
        finally
        {
            await DeleteConsumerBestEffortAsync(stream, consumerName).ConfigureAwait(false);
        }
    }

    private async Task<ulong> ResolveStartStreamSeqAsync(
        INatsJSStream stream,
        SessionId sessionId,
        string subject,
        ulong afterSequence,
        CancellationToken ct)
    {
        ulong firstStreamSeq = Math.Max(1UL, stream.Info.State.FirstSeq);
        if (afterSequence == 0)
        {
            return firstStreamSeq;
        }

        if (_cursorHints.TryGetValue(sessionId.Value, out CursorHint hint)
            && hint.LogicalSeq == afterSequence
            && hint.StreamSeq >= firstStreamSeq)
        {
            NatsMsg<byte[]> probe = await stream.GetDirectAsync(
                new StreamMsgGetRequest { Seq = hint.StreamSeq },
                NatsRawSerializer<byte[]>.Default,
                ct).ConfigureAwait(false);

            if (probe.Headers?.Code is null or < 400
                && string.Equals(probe.Subject, subject, StringComparison.Ordinal)
                && TryReadUlongHeader(probe.Headers, SessionSequenceHeader) == afterSequence)
            {
                return hint.StreamSeq + 1;
            }
        }

        return firstStreamSeq;
    }

    private async Task<NatsJSOrderedConsumerOpts> BuildWatchOptionsAsync(
        INatsJSStream stream,
        string subject,
        ulong afterSequence,
        CancellationToken ct)
    {
        if (afterSequence > 0 && stream.Info.Config.AllowDirect)
        {
            SubjectHead head = await GetLastSubjectEntryAsync(stream, subject, ct).ConfigureAwait(false);
            if (head.LogicalSeq == afterSequence && head.StreamSeq > 0)
            {
                return new NatsJSOrderedConsumerOpts
                {
                    FilterSubjects = [subject],
                    DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence,
                    OptStartSeq = head.StreamSeq + 1,
                };
            }
        }

        return new NatsJSOrderedConsumerOpts
        {
            FilterSubjects = [subject],
            DeliverPolicy = ConsumerConfigDeliverPolicy.All,
        };
    }

    private async Task<SubjectHead> GetLastSubjectEntryAsync(
        INatsJSStream stream,
        string subject,
        CancellationToken ct)
    {
        if (stream.Info.Config.AllowDirect)
        {
            NatsMsg<byte[]> msg = await stream.GetDirectAsync(
                new StreamMsgGetRequest { LastBySubj = subject },
                NatsRawSerializer<byte[]>.Default,
                ct).ConfigureAwait(false);

            if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is null)
            {
                return SubjectHead.Empty;
            }

            if (msg.Headers?.Code is >= 400)
            {
                throw new FabricUnavailableException(
                    $"JetStream DirectGet LastBySubj failed for '{subject}': {msg.Headers.Code} {msg.Headers.MessageText}.");
            }

            ulong streamSeq = TryReadUlongHeader(msg.Headers, NatsSequenceHeader) ?? 0;
            ulong logicalSeq = TryReadUlongHeader(msg.Headers, SessionSequenceHeader)
                ?? _serializer.Deserialize<AgentEvent>(msg.Data).Sequence;
            string? msgId = null;
            if (msg.Headers is { } msgHeaders)
            {
                _ = msgHeaders.TryGetLastValue(NatsContentHeaders.MessageId, out msgId);
            }

            return new SubjectHead(streamSeq, logicalSeq, msgId);
        }

        return await GetLastSubjectEntryFallbackAsync(stream, subject, ct).ConfigureAwait(false);
    }

    private static async Task<SubjectHead> GetLastSubjectEntryFallbackAsync(
        INatsJSStream stream,
        string subject,
        CancellationToken ct)
    {
        try
        {
            StreamMsgGetResponse response = await stream
                .GetAsync(new StreamMsgGetRequest { LastBySubj = subject }, ct)
                .ConfigureAwait(false);

            ulong logicalSeq = ExtractHeaderUlong(response.Message.Hdrs, SessionSequenceHeader) ?? response.Message.Seq;
            string? msgId = ExtractHeaderValue(response.Message.Hdrs, NatsContentHeaders.MessageId);
            return new SubjectHead(response.Message.Seq, logicalSeq, msgId);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return SubjectHead.Empty;
        }
    }

    private async Task<AgentEvent> RecoverLostAckOrThrowAsync(
        INatsJSStream stream,
        string subject,
        AgentEvent evt,
        ulong expectedLastSequence,
        string msgId,
        string originalErrorMessage,
        bool allowStaleHintRetry,
        CancellationToken ct)
    {
        ulong candidateLogicalSeq = expectedLastSequence + 1;
        SubjectHead head = await GetLastSubjectEntryAsync(stream, subject, ct).ConfigureAwait(false);

        if (head.LogicalSeq == candidateLogicalSeq
            && string.Equals(head.MsgId, msgId, StringComparison.Ordinal))
        {
            return evt with { Sequence = candidateLogicalSeq, PublishedAtUtc = ResolveTimestamp(evt) };
        }

        if (head.LogicalSeq > candidateLogicalSeq
            && await HasLandedMsgIdAsync(stream, subject, candidateLogicalSeq, msgId, ct).ConfigureAwait(false))
        {
            return evt with { Sequence = candidateLogicalSeq, PublishedAtUtc = ResolveTimestamp(evt) };
        }

        if (allowStaleHintRetry && head.LogicalSeq == expectedLastSequence)
        {
            _cursorHints[evt.SessionId.Value] = new CursorHint(head.LogicalSeq, head.StreamSeq);
            return await PublishSingleWithCasAsync(
                stream,
                subject,
                evt,
                msgId,
                candidateLogicalSeq,
                expectedLastSequence,
                head.StreamSeq,
                allowStaleHintRetry: false,
                ct).ConfigureAwait(false);
        }

        throw new SessionConflictException(
            evt.SessionId,
            $"Expected last sequence {expectedLastSequence} for session '{evt.SessionId.Value}', " +
            $"but subject head diverged ({originalErrorMessage}).");
    }

    private static async Task<bool> HasLandedMsgIdAsync(
        INatsJSStream stream,
        string subject,
        ulong targetLogicalSeq,
        string expectedMsgId,
        CancellationToken ct)
    {
        ulong nextStreamSeq = Math.Max(1UL, stream.Info.State.FirstSeq);

        while (true)
        {
            NatsMsg<byte[]> msg = await stream.GetDirectAsync(
                new StreamMsgGetRequest { Seq = nextStreamSeq, NextBySubj = subject },
                NatsRawSerializer<byte[]>.Default,
                ct).ConfigureAwait(false);

            if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is null)
            {
                return false;
            }

            ulong streamSeq = TryReadUlongHeader(msg.Headers, NatsSequenceHeader) ?? nextStreamSeq;
            ulong logicalSeq = TryReadUlongHeader(msg.Headers, SessionSequenceHeader) ?? 0;
            if (logicalSeq == targetLogicalSeq)
            {
                string? landedMsgId = null;
                msg.Headers?.TryGetLastValue(NatsContentHeaders.MessageId, out landedMsgId);
                return string.Equals(landedMsgId, expectedMsgId, StringComparison.Ordinal);
            }

            if (logicalSeq > targetLogicalSeq)
            {
                return false;
            }

            nextStreamSeq = streamSeq + 1;
        }
    }

    private async Task<INatsJSStream> EnsureEventsStreamAsync(CancellationToken ct)
    {
        Task<INatsJSStream>? cached = Volatile.Read(ref _eventsStreamTask);
        if (cached is not null)
        {
            try
            {
                return await cached.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                if (cached.IsFaulted || cached.IsCanceled)
                {
                    _ = Interlocked.CompareExchange(ref _eventsStreamTask, null, cached);
                }

                throw;
            }
        }

        Task<INatsJSStream> createTask = CreateOrUpdateEventsStreamAsync(ct);
        Task<INatsJSStream> winner = Interlocked.CompareExchange(ref _eventsStreamTask, createTask, null) ?? createTask;
        try
        {
            return await winner.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (winner.IsFaulted || winner.IsCanceled)
            {
                _ = Interlocked.CompareExchange(ref _eventsStreamTask, null, winner);
            }

            throw;
        }
    }

    private async Task<INatsJSStream> CreateOrUpdateEventsStreamAsync(CancellationToken ct)
    {
        try
        {
            StreamConfig config = _provisioner.BuildEventsStreamSpec().ToStreamConfig() with
            {
                AllowAtomicPublish = true,
            };
            return await _provisioner.JetStream
                .CreateOrUpdateStreamAsync(config, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"Failed to ensure consolidated event stream '{_subjects.EventsStream}': {ex.Message}",
                ex);
        }
    }

    private async Task<INatsJSStream?> TryGetEventsStreamAsync(CancellationToken ct)
    {
        Task<INatsJSStream>? cached = Volatile.Read(ref _eventsStreamTask);
        if (cached is { IsCompletedSuccessfully: true })
        {
            return await cached.ConfigureAwait(false);
        }

        try
        {
            INatsJSStream stream = await _provisioner.JetStream
                .GetStreamAsync(_subjects.EventsStream, request: null, ct)
                .ConfigureAwait(false);
            _ = Interlocked.CompareExchange(ref _eventsStreamTask, Task.FromResult(stream), null);
            return stream;
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return null;
        }
    }

    private List<AgentEvent> StampBatch(IReadOnlyList<AgentEvent> events, ulong baseLogicalSeq)
    {
        List<AgentEvent> stamped = new(events.Count);
        for (int i = 0; i < events.Count; i++)
        {
            AgentEvent evt = events[i];
            stamped.Add(evt with
            {
                Sequence = baseLogicalSeq + (ulong)i + 1,
                PublishedAtUtc = ResolveTimestamp(evt),
            });
        }

        return stamped;
    }

    private NatsHeaders CreateEventHeaders(string msgId, ulong logicalSeq)
    {
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);
        headers[SessionSequenceHeader] = logicalSeq.ToString(CultureInfo.InvariantCulture);
        return headers;
    }

    private DateTimeOffset ResolveTimestamp(AgentEvent evt) =>
        evt.PublishedAtUtc == default ? _timeProvider.GetUtcNow() : evt.PublishedAtUtc;

    private static void ValidateBatchSession(SessionId sessionId, IReadOnlyList<AgentEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is null)
            {
                throw new ArgumentException($"Batch event at index {i} must not be null.", nameof(events));
            }

            if (events[i].SessionId != sessionId)
            {
                throw new ArgumentException(
                    $"Batch event at index {i} belongs to session '{events[i].SessionId.Value}', expected '{sessionId.Value}'.",
                    nameof(events));
            }
        }
    }

    private static async Task DeleteConsumerBestEffortAsync(INatsJSStream stream, string consumerName)
    {
        try
        {
            _ = await stream.DeleteConsumerAsync(consumerName, CancellationToken.None).ConfigureAwait(false);
        }
        catch (NatsJSApiException)
        {
            // Best-effort ephemeral consumer cleanup.
        }
        catch (NatsException)
        {
            // Best-effort ephemeral consumer cleanup.
        }
    }

    private static string BuildMessageId(AgentEvent evt) =>
        string.IsNullOrWhiteSpace(evt.EventId)
            ? $"{evt.SessionId.Value}:{evt.JournalEpoch}:{evt.Sequence}"
            : $"{evt.SessionId.Value}:{evt.EventId}";

    private static ulong? TryReadUlongHeader(NatsHeaders? headers, string name)
    {
        if (headers is not null
            && headers.TryGetLastValue(name, out string? rawValue)
            && ulong.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed))
        {
            return parsed;
        }

        return null;
    }

    private static ulong? ExtractHeaderUlong(string? rawHeaders, string name)
    {
        string? rawValue = ExtractHeaderValue(rawHeaders, name);
        return ulong.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed)
            ? parsed
            : null;
    }

    private static string? ExtractHeaderValue(string? rawHeaders, string name)
    {
        if (string.IsNullOrWhiteSpace(rawHeaders))
        {
            return null;
        }

        string decoded = rawHeaders;
        if (!rawHeaders.StartsWith("NATS/1.0", StringComparison.Ordinal))
        {
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(rawHeaders));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        string prefix = name + ":";
        foreach (string line in decoded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return null;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct SubjectHead(ulong StreamSeq, ulong LogicalSeq, string? MsgId)
    {
        public static SubjectHead Empty => new(0, 0, null);
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct CursorHint(ulong LogicalSeq, ulong StreamSeq);
}
