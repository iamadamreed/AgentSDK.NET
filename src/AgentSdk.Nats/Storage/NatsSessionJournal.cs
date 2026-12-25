using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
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
/// JetStream-backed <see cref="ISessionJournal"/> storing each session's durable event log
/// in a dedicated <c>&lt;P&gt;_EV_&lt;sid&gt;</c> stream with optimistic CAS and deterministic lost-ack recovery.
/// </summary>
public sealed class NatsSessionJournal : ISessionJournal
{
    private const int WrongLastSequenceErrCode = 10071;
    private const int StreamNotFoundHttpCode = 404;

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, bool> _ensuredStreams = new(StringComparer.Ordinal);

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
        await EnsureStreamAsync(evt.SessionId, ct).ConfigureAwait(false);

        string msgId = BuildMessageId(evt);
        string subject = _subjects.SessionEventSubject(evt.SessionId);
        byte[] payload = _serializer.Serialize(evt).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);
        NatsJSPubOpts opts = new()
        {
            MsgId = msgId,
            ExpectedLastSequence = expectedLastSequence,
        };

        try
        {
            PubAckResponse ack = await _provisioner.JetStream
                .PublishAsync(subject, payload, NatsRawSerializer<byte[]>.Default, opts, headers, ct)
                .ConfigureAwait(false);

            if (ack.Error is not null)
            {
                if (expectedLastSequence.HasValue && IsWrongLastSequence(ack.Error.ErrCode, ack.Error.Description))
                {
                    return await RecoverLostAckOrThrowAsync(
                        evt,
                        expectedLastSequence.Value,
                        msgId,
                        ack.Error.Description ?? "wrong last sequence",
                        ct).ConfigureAwait(false);
                }

                throw new FabricUnavailableException(
                    $"JetStream rejected append for session '{evt.SessionId.Value}': {ack.Error.Description ?? $"errCode {ack.Error.ErrCode}"}.");
            }

            return evt with { Sequence = ack.Seq, PublishedAtUtc = ResolveTimestamp(evt) };
        }
        catch (NatsJSApiException ex) when (expectedLastSequence.HasValue && IsWrongLastSequence(ex.Error.ErrCode, ex.Message))
        {
            return await RecoverLostAckOrThrowAsync(evt, expectedLastSequence.Value, msgId, ex.Message, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"JetStream append failed for session '{evt.SessionId.Value}': {ex.Message}",
                ex);
        }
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

        INatsJSStream? stream = await TryGetStreamAsync(sessionId, ct).ConfigureAwait(false);
        if (stream is null || stream.Info.State.LastSeq <= afterSequence)
        {
            return [];
        }

        ulong startSeq = Math.Max(afterSequence + 1, Math.Max(1UL, stream.Info.State.FirstSeq));
        ulong lastSeq = stream.Info.State.LastSeq;

        if (stream.Info.Config.AllowDirect)
        {
            return await ReadRangeDirectAsync(stream, sessionId, startSeq, lastSeq, maxCount, ct)
                .ConfigureAwait(false);
        }

        return await ReadRangeViaConsumerAsync(stream, startSeq, maxCount, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<AgentEvent>> ReadRangeDirectAsync(
        INatsJSStream stream,
        SessionId sessionId,
        ulong startSeq,
        ulong lastSeq,
        int maxCount,
        CancellationToken ct)
    {
        string subject = _subjects.SessionEventSubject(sessionId);
        List<AgentEvent> results = [];
        ulong nextSeq = startSeq;

        while (results.Count < maxCount && nextSeq <= lastSeq)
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
                    $"JetStream DirectGet failed for session '{sessionId.Value}' at sequence {nextSeq}: " +
                    $"{msg.Headers.Code} {msg.Headers.MessageText}.");
            }

            ulong seq = TryReadSequenceHeader(msg.Headers) ?? nextSeq;
            AgentEvent deserialized = _serializer.Deserialize<AgentEvent>(msg.Data);
            results.Add(deserialized with { Sequence = seq });
            nextSeq = seq + 1;
        }

        return results;
    }

    private async Task<IReadOnlyList<AgentEvent>> ReadRangeViaConsumerAsync(
        INatsJSStream stream,
        ulong startSeq,
        int maxCount,
        CancellationToken ct)
    {
        string consumerName = $"read-{Guid.NewGuid():N}";
        ConsumerConfig config = new(consumerName)
        {
            DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence,
            OptStartSeq = startSeq,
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

                ulong seq = msg.Metadata?.Sequence.Stream ?? 0;
                AgentEvent deserialized = _serializer.Deserialize<AgentEvent>(msg.Data);
                results.Add(deserialized with { Sequence = seq });
            }

            return results;
        }
        finally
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
    }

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

    /// <inheritdoc />
    public async Task<ulong> GetLastSequenceAsync(SessionId sessionId, CancellationToken ct = default)
    {
        INatsJSStream? stream = await TryGetStreamAsync(sessionId, ct).ConfigureAwait(false);
        return stream?.Info.State.LastSeq ?? 0;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> WatchAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await EnsureStreamAsync(sessionId, ct).ConfigureAwait(false);

        string streamName = _subjects.SessionEventStream(sessionId);
        INatsJSConsumer consumer = await _provisioner.JetStream.CreateOrderedConsumerAsync(
            streamName,
            new NatsJSOrderedConsumerOpts
            {
                DeliverPolicy = ConsumerConfigDeliverPolicy.ByStartSequence,
                OptStartSeq = afterSequence + 1,
            },
            ct).ConfigureAwait(false);

        await foreach (INatsJSMsg<byte[]> msg in consumer
            .ConsumeAsync(NatsRawSerializer<byte[]>.Default, opts: null, ct)
            .ConfigureAwait(false))
        {
            if (msg.Data is null)
            {
                continue;
            }

            ulong seq = msg.Metadata?.Sequence.Stream ?? 0;
            AgentEvent deserialized = _serializer.Deserialize<AgentEvent>(msg.Data);
            yield return deserialized with { Sequence = seq };
        }
    }

    /// <summary>Gets the underlying NATS connection associated with this journal.</summary>
    internal INatsConnection Connection => _connection;

    private async Task EnsureStreamAsync(SessionId sessionId, CancellationToken ct)
    {
        if (_ensuredStreams.ContainsKey(sessionId.Value))
        {
            return;
        }

        await _provisioner.EnsureSessionEventStreamAsync(sessionId, ct).ConfigureAwait(false);
        _ensuredStreams[sessionId.Value] = true;
    }

    private async Task<INatsJSStream?> TryGetStreamAsync(SessionId sessionId, CancellationToken ct)
    {
        string streamName = _subjects.SessionEventStream(sessionId);
        try
        {
            return await _provisioner.JetStream.GetStreamAsync(streamName, request: null, ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return null;
        }
    }

    private async Task<AgentEvent> RecoverLostAckOrThrowAsync(
        AgentEvent evt,
        ulong expectedLastSequence,
        string msgId,
        string originalErrorMessage,
        CancellationToken ct)
    {
        ulong candidateSeq = expectedLastSequence + 1;
        string streamName = _subjects.SessionEventStream(evt.SessionId);

        try
        {
            INatsJSStream stream = await _provisioner.JetStream
                .GetStreamAsync(streamName, request: null, ct)
                .ConfigureAwait(false);
            StreamMsgGetResponse response = await stream
                .GetAsync(new StreamMsgGetRequest { Seq = candidateSeq }, ct)
                .ConfigureAwait(false);

            string? landedMsgId = ExtractMsgIdHeader(response.Message?.Hdrs);
            if (string.Equals(landedMsgId, msgId, StringComparison.Ordinal))
            {
                return evt with { Sequence = candidateSeq, PublishedAtUtc = ResolveTimestamp(evt) };
            }
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            // Fall through to conflict exception below.
        }

        throw new SessionConflictException(
            evt.SessionId,
            $"Expected last sequence {expectedLastSequence} for session '{evt.SessionId.Value}', " +
            $"but stream head diverged ({originalErrorMessage}).");
    }

    private static bool IsWrongLastSequence(int? errCode, string? message) =>
        errCode == WrongLastSequenceErrCode
        || (message?.Contains("wrong last sequence", StringComparison.OrdinalIgnoreCase) == true);

    private static string BuildMessageId(AgentEvent evt) =>
        string.IsNullOrWhiteSpace(evt.EventId)
            ? $"{evt.SessionId.Value}:{evt.JournalEpoch}:{evt.Sequence}"
            : $"{evt.SessionId.Value}:{evt.EventId}";

    private DateTimeOffset ResolveTimestamp(AgentEvent evt) =>
        evt.PublishedAtUtc == default ? _timeProvider.GetUtcNow() : evt.PublishedAtUtc;

    private static string? ExtractMsgIdHeader(string? rawHeaders)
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

        string prefix = NatsContentHeaders.MessageId + ":";
        foreach (string line in decoded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return null;
    }
}
