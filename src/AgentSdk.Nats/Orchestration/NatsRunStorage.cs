using System.Globalization;
#if NET11_0_OR_GREATER
using System.Buffers;
using System.IO.Compression;
using Microsoft.IO;
#endif
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.BehaviorTree;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Payloads;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Orchestration;

internal static class NatsRunStorage
{
    private const int StreamNotFoundHttpCode = 404;
    private const int MaxSnapshotCasAttempts = 6;
    private const int MaxLostAckScanCount = 1024;
#if NET11_0_OR_GREATER
    private const int ZstdCompressionThresholdChars = 4096;
#endif

    public static string BuildInputMessageId(RunId runId, string inputId) =>
        $"runin:{SubjectRegistry.SanitizeToken(runId.Value)}:{SubjectRegistry.SanitizeToken(inputId)}";

    public static string SnapshotKey(RunId runId) =>
        $"run.snap.{SubjectRegistry.SanitizeToken(runId.Value)}";

    public static string BuildEffectIdempotencyKey(RunId runId, ulong sequence, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"fx-{runId.Value}-{sequence}-{index}");

    public static IReadOnlyList<WorkItem> BuildEffectWorkItems(
        RunId runId,
        ulong sequence,
        IReadOnlyList<BehaviorEffect> effects)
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

    public static async Task<IReadOnlyList<(ulong Sequence, NatsRunInputEnvelope Envelope)>> ReadInputsAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        RunId runId,
        ulong afterSequence,
        CancellationToken ct)
    {
        INatsJSStream? stream = await TryGetRunInputStreamAsync(provisioner, subjects, ct).ConfigureAwait(false);
        if (stream is null || stream.Info.State.LastSeq <= afterSequence)
        {
            return [];
        }

        string subject = subjects.RunInputSubject(runId);
        ulong nextSeq = Math.Max(afterSequence + 1, Math.Max(1UL, stream.Info.State.FirstSeq));
        ulong lastSeq = stream.Info.State.LastSeq;
        List<(ulong Sequence, NatsRunInputEnvelope Envelope)> results = [];
        AgentNatsSerializer<NatsRunInputEnvelope> envelopeSerializer = AgentNatsSerializer<NatsRunInputEnvelope>.GetOrCreate(serializer);

        while (nextSeq <= lastSeq)
        {
            ct.ThrowIfCancellationRequested();
            NatsMsg<NatsRunInputEnvelope> msg = await stream.GetDirectAsync(
                new StreamMsgGetRequest { Seq = nextSeq, NextBySubj = subject },
                envelopeSerializer,
                ct).ConfigureAwait(false);

            if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is not { } envelope)
            {
                break;
            }

            if (msg.Headers?.Code is >= 400)
            {
                throw new FabricUnavailableException(
                    $"DirectGet on '{subjects.RunInputStream}' failed for run '{runId.Value}' at sequence {nextSeq}: " +
                    $"{msg.Headers.Code} {msg.Headers.MessageText}.");
            }

            ulong seq = TryReadSequenceHeader(msg.Headers) ?? nextSeq;
            results.Add((seq, envelope));
            nextSeq = seq + 1;
        }

        return results;
    }

    public static async Task<NatsRunSnapshotRecord?> TryLoadSnapshotAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        RunId runId,
        CancellationToken ct)
    {
        (NatsRunSnapshotRecord? record, _) = await TryLoadSnapshotEntryAsync(provisioner, subjects, serializer, runId, ct)
            .ConfigureAwait(false);
        return record;
    }

    public static async Task<bool> SaveSnapshotAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider timeProvider,
        RunId runId,
        ulong lastFoldedSequence,
        string? flowHash,
        string stateJson,
        CancellationToken ct)
    {
        INatsKVStore meta = await provisioner.GetKvStoreAsync(subjects.MetaBucket, ct).ConfigureAwait(false);
        string key = SnapshotKey(runId);
        (string storedJson, string? compressedBase64) = EncodeSnapshotState(stateJson);
        NatsRunSnapshotRecord record = new()
        {
            RunId = runId.Value,
            LastFoldedSequence = lastFoldedSequence,
            FlowHash = flowHash,
            StateJson = storedJson,
            CompressedStateZstdBase64 = compressedBase64,
            UpdatedAtUtc = timeProvider.GetUtcNow(),
        };

        for (int attempt = 0; attempt < MaxSnapshotCasAttempts; attempt++)
        {
            (NatsRunSnapshotRecord? existing, ulong rev) =
                await TryLoadSnapshotEntryAsync(provisioner, subjects, serializer, runId, ct).ConfigureAwait(false);
            if (existing is not null && existing.LastFoldedSequence >= lastFoldedSequence)
            {
                return false;
            }

            (bool saved, _) = await NatsKvCasHelper.TryWriteCasAsync(meta, key, record, serializer, rev, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<ulong> PublishWithLostAckRecoveryAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        RunId runId,
        string subject,
        ReadOnlyMemory<byte> payload,
        NatsJSPubOpts opts,
        NatsHeaders headers,
        string msgId,
        CancellationToken ct)
    {
        try
        {
            PubAckResponse ack = await provisioner.JetStream
                .PublishAsync(subject, payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts, headers, ct)
                .ConfigureAwait(false);

            if (ack.Error is null)
            {
                return ack.Seq;
            }

            if (opts.ExpectedLastSubjectSequence.HasValue && NatsKvCasHelper.IsWrongLastSequence(ack.Error.ErrCode, ack.Error.Description))
            {
                string detail = ack.Error.Description ?? "wrong last sequence";
                return await RecoverLostAckOrThrowAsync(provisioner, subjects, runId, subject, opts.ExpectedLastSubjectSequence.Value, msgId, detail, ct)
                    .ConfigureAwait(false);
            }

            throw new FabricUnavailableException(
                $"JetStream rejected run-input append for '{runId.Value}': {ack.Error.Description ?? $"errCode {ack.Error.ErrCode}"}.");
        }
        catch (NatsJSApiException ex) when (opts.ExpectedLastSubjectSequence.HasValue && NatsKvCasHelper.IsWrongLastSequence(ex.Error.ErrCode, ex.Message))
        {
            return await RecoverLostAckOrThrowAsync(provisioner, subjects, runId, subject, opts.ExpectedLastSubjectSequence.Value, msgId, ex.Message, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException($"JetStream run-input append failed for '{runId.Value}': {ex.Message}", ex);
        }
    }

    public static string DecodeSnapshotState(NatsRunSnapshotRecord snapshot)
    {
        if (string.IsNullOrEmpty(snapshot.CompressedStateZstdBase64))
        {
            return snapshot.StateJson;
        }

#if NET11_0_OR_GREATER
        string base64 = snapshot.CompressedStateZstdBase64;
        int maxCompressedBytes = (base64.Length * 3 / 4) + 4;
        byte[] compressedBuffer = ArrayPool<byte>.Shared.Rent(maxCompressedBytes);
        try
        {
            if (!Convert.TryFromBase64String(base64, compressedBuffer, out int compressedLength))
            {
                throw new FormatException($"Run snapshot for '{snapshot.RunId}' contains invalid Base64 payload.");
            }

            using RecyclableMemoryStream input = NatsRecyclableStreams.GetStream("nats.run.zstd.in");
            input.Write(compressedBuffer.AsSpan(0, compressedLength));
            input.Position = 0;
            using ZstandardStream zstd = new(input, CompressionMode.Decompress, leaveOpen: true);
            using RecyclableMemoryStream output = NatsRecyclableStreams.GetStream("nats.run.zstd.out");
            zstd.CopyTo(output);
            return Encoding.UTF8.GetString(output.GetReadOnlySequence());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressedBuffer);
        }
#else
        throw new NotSupportedException(
            $"Run snapshot for '{snapshot.RunId}' is Zstd-compressed and requires .NET 11 or later to decompress.");
#endif
    }

    private static (string StateJson, string? CompressedStateZstdBase64) EncodeSnapshotState(string stateJson)
    {
#if NET11_0_OR_GREATER
        if (stateJson.Length > ZstdCompressionThresholdChars)
        {
            using RecyclableMemoryStream compressed = NatsRecyclableStreams.GetStream("nats.run.zstd.enc");
            using (ZstandardStream zstd = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                WriteUtf8ToStreamPooled(stateJson.AsSpan(), zstd);
            }

            return (string.Empty, EncodeSequenceToBase64(compressed.GetReadOnlySequence()));
        }
#endif
        return (stateJson, null);
    }

#if NET11_0_OR_GREATER
    private static void WriteUtf8ToStreamPooled(ReadOnlySpan<char> text, Stream destination)
    {
        byte[] utf8Chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            Encoder encoder = Encoding.UTF8.GetEncoder();
            ReadOnlySpan<char> remaining = text;
            while (!remaining.IsEmpty)
            {
                encoder.Convert(remaining, utf8Chunk, flush: false, out int charsUsed, out int bytesUsed, out _);
                if (bytesUsed > 0)
                {
                    destination.Write(utf8Chunk, 0, bytesUsed);
                }

                remaining = remaining[charsUsed..];
            }

            bool completed;
            do
            {
                encoder.Convert([], utf8Chunk, flush: true, out _, out int bytesUsed, out completed);
                if (bytesUsed > 0)
                {
                    destination.Write(utf8Chunk, 0, bytesUsed);
                }
            }
            while (!completed);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(utf8Chunk);
        }
    }

    private static string EncodeSequenceToBase64(in ReadOnlySequence<byte> sequence)
    {
        if (sequence.IsSingleSegment)
        {
            return Convert.ToBase64String(sequence.FirstSpan);
        }

        int length = checked((int)sequence.Length);
        byte[] contiguous = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            sequence.CopyTo(contiguous);
            return Convert.ToBase64String(contiguous.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(contiguous);
        }
    }
#endif

    private static async Task<ulong> RecoverLostAckOrThrowAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        RunId runId,
        string subject,
        ulong expectedLastSubjectSequence,
        string msgId,
        string originalError,
        CancellationToken ct)
    {
        INatsJSStream? stream = await TryGetRunInputStreamAsync(provisioner, subjects, ct).ConfigureAwait(false);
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

    private static async Task<INatsJSStream?> TryGetRunInputStreamAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        CancellationToken ct)
    {
        try
        {
            return await provisioner.JetStream
                .GetStreamAsync(subjects.RunInputStream, request: null, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return null;
        }
    }

    private static async Task<(NatsRunSnapshotRecord? Record, ulong Revision)> TryLoadSnapshotEntryAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        RunId runId,
        CancellationToken ct)
    {
        INatsKVStore meta = await provisioner.GetKvStoreAsync(subjects.MetaBucket, ct).ConfigureAwait(false);
        (NatsRunSnapshotRecord? record, ulong revision, bool found) = await NatsKvCasHelper
            .TryReadEntryAsync<NatsRunSnapshotRecord>(meta, SnapshotKey(runId), serializer, ct)
            .ConfigureAwait(false);
        return found ? (record, revision) : (null, 0);
    }

    private static (string PayloadType, string PayloadJson, WorkPriorityLane Lane) EncodeEffect(
        RunId runId,
        ulong sequence,
        int index,
        BehaviorEffect effect) =>
        effect switch
        {
            SpawnAgentEffect spawn => (
                "fx.spawn_agent",
                WorkItemPayloadSerializer.Serialize(new SpawnAgentWorkPayload(
                    runId.Value, sequence, index, spawn.AgentSlug, spawn.NodeId, spawn.PromptTemplate, spawn.SessionMode)),
                WorkPriorityLane.P2BatchFactory),
            CancelAgentEffect cancel => (
                "fx.cancel_agent",
                WorkItemPayloadSerializer.Serialize(new CancelAgentWorkPayload(
                    runId.Value, sequence, index, cancel.NodeId, cancel.Reason)),
                WorkPriorityLane.P0Interactive),
            EvaluateGateEffect gate => (
                "fx.evaluate_gate",
                WorkItemPayloadSerializer.Serialize(new EvaluateGateWorkPayload(
                    runId.Value, sequence, index, gate.GateName, gate.NodeId)),
                WorkPriorityLane.P1InFlightAndWarmForks),
            ParkForHumanEffect park => (
                "fx.park_for_human",
                WorkItemPayloadSerializer.Serialize(new ParkForHumanWorkPayload(
                    runId.Value, sequence, index, park.Reason, park.ParkedSummary)),
                WorkPriorityLane.P0Interactive),
            EscalateEffect escalate => (
                "fx.escalate",
                WorkItemPayloadSerializer.Serialize(new EscalateWorkPayload(
                    runId.Value, sequence, index, escalate.Reason, escalate.NodeId)),
                WorkPriorityLane.P0Interactive),
            CompleteRunEffect complete => (
                "fx.complete_run",
                WorkItemPayloadSerializer.Serialize(new CompleteRunWorkPayload(
                    runId.Value, sequence, index, complete.Outcome, complete.NodeId)),
                WorkPriorityLane.P1InFlightAndWarmForks),
            _ => throw new NotSupportedException($"Unsupported BehaviorEffect type '{effect.GetType().Name}'."),
        };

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
