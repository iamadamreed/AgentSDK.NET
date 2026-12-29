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
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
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

    public static string StepOwnershipKey(RunId runId, string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        return $"run.step.{SubjectRegistry.SanitizeToken(runId.Value)}.{SubjectRegistry.SanitizeToken(nodeId)}";
    }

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
            BehaviorEffect effect = effects[i];
            (string payloadType, string payloadJson, WorkPriorityLane lane) = EncodeEffect(runId, sequence, i, effect);
            items[i] = ApplyPlacement(
                new WorkItem
                {
                    Id = key,
                    IdempotencyKey = key,
                    RootRunId = runId,
                    Lane = lane,
                    RoutingMode = RoutingMode.CapabilityPool,
                    PayloadType = payloadType,
                    PayloadJson = payloadJson,
                },
                GetEffectPlacement(effect));
        }

        return items;
    }

    public static async Task<IReadOnlyList<WorkItem>> BuildAndEnrichEffectWorkItemsAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider timeProvider,
        NatsRunCoordinatorOptions? options,
        RunId runId,
        ulong sequence,
        IReadOnlyList<BehaviorEffect> effects,
        CancellationToken ct)
    {
        IReadOnlyList<WorkItem> baseItems = BuildEffectWorkItems(runId, sequence, effects);
        if (baseItems.Count == 0)
        {
            return baseItems;
        }

        WorkItem[] enriched = new WorkItem[baseItems.Count];
        for (int i = 0; i < baseItems.Count; i++)
        {
            BehaviorEffect effect = effects[i];
            WorkItem item = ApplyCapabilityPackageEnrichment(baseItems[i], effect, options?.CapabilityRegistry);
            item = await ApplyStepOwnershipEnrichmentAsync(
                provisioner,
                subjects,
                serializer,
                timeProvider,
                options,
                runId,
                sequence,
                i,
                item,
                effect,
                ct).ConfigureAwait(false);
            item = await ApplyCustomEnricherAsync(item, effect, options?.WorkItemEnricher, ct).ConfigureAwait(false);
            enriched[i] = item;
        }

        return enriched;
    }

    public static async Task<bool> RecordStepOwnershipAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider timeProvider,
        RunId runId,
        string nodeId,
        SessionId sessionId,
        WorkerId ownerWorkerId,
        ulong workerEpoch,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId.Value, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerWorkerId.Value, nameof(ownerWorkerId));

        INatsKVStore meta = await provisioner.GetKvStoreAsync(subjects.MetaBucket, ct).ConfigureAwait(false);
        string key = StepOwnershipKey(runId, nodeId);
        DateTimeOffset now = timeProvider.GetUtcNow();

        (bool saved, _, _) = await NatsKvCasHelper
            .UpdateCasAsync<NatsRunStepOwnershipRecord>(
                meta,
                key,
                serializer,
                MaxSnapshotCasAttempts,
                (existing, _) =>
                {
                    if (existing is not null
                        && string.Equals(existing.SessionId, sessionId.Value, StringComparison.Ordinal)
                        && workerEpoch < existing.WorkerEpoch)
                    {
                        return null;
                    }

                    return new NatsRunStepOwnershipRecord
                    {
                        RunId = runId.Value,
                        NodeId = nodeId,
                        SessionId = sessionId.Value,
                        OwnerWorkerId = ownerWorkerId.Value,
                        WorkerEpoch = workerEpoch,
                        UpdatedAtUtc = now,
                    };
                },
                ct)
            .ConfigureAwait(false);
        return saved;
    }

    public static async Task<NatsRunStepOwnershipRecord?> TryGetStepOwnershipAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        RunId runId,
        string nodeId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        INatsKVStore meta = await provisioner.GetKvStoreAsync(subjects.MetaBucket, ct).ConfigureAwait(false);
        (NatsRunStepOwnershipRecord? record, _, bool found) = await NatsKvCasHelper
            .TryReadEntryAsync<NatsRunStepOwnershipRecord>(meta, StepOwnershipKey(runId, nodeId), serializer, ct)
            .ConfigureAwait(false);
        return found ? record : null;
    }

    public static async Task ClearStepOwnershipAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        RunId runId,
        string nodeId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        INatsKVStore meta = await provisioner.GetKvStoreAsync(subjects.MetaBucket, ct).ConfigureAwait(false);
        await meta.DeleteAsync(StepOwnershipKey(runId, nodeId), cancellationToken: ct).ConfigureAwait(false);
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

    private static NodePlacementSpec? GetEffectPlacement(BehaviorEffect effect) => effect switch
    {
        SpawnAgentEffect spawn => spawn.Placement,
        EvaluateGateEffect gate => gate.Placement,
        _ => null,
    };

    private static WorkItem ApplyPlacement(WorkItem item, NodePlacementSpec? placement)
    {
        if (placement is null)
        {
            return item;
        }

        WorkItem updated = item;
        if (placement.TargetWorkerId is { } target && !string.IsNullOrWhiteSpace(target.Value))
        {
            updated = updated with
            {
                PreferredWorkerId = target,
                RoutingMode = placement.StrictTarget ? RoutingMode.StrictHost : RoutingMode.HostAffinity,
            };
        }

        if (placement.PlacementTags.Count > 0)
        {
            updated = updated with { PlacementTags = [.. placement.PlacementTags] };
        }

        if (placement.RequiredHostCapabilities.Count > 0)
        {
            updated = updated with { RequiredHostCapabilities = [.. placement.RequiredHostCapabilities] };
        }

        return updated;
    }

    private static WorkItem ApplyCapabilityPackageEnrichment(
        WorkItem item,
        BehaviorEffect effect,
        ICapabilityRegistry? capabilityRegistry)
    {
        if (effect is not SpawnAgentEffect spawn || capabilityRegistry?.GetAgent(spawn.AgentSlug) is not { } pkg)
        {
            return item;
        }

        return item with
        {
            PlacementTags = MergeOrdinalStrings(pkg.PlacementTags, item.PlacementTags),
            RequiredToolchains = MergeToolchains(pkg.RequiredToolchains, item.RequiredToolchains),
            RequiredProvider = item.RequiredProvider ?? pkg.Model.PreferredProvider,
            FallbackProviders = item.FallbackProviders.Count > 0
                ? item.FallbackProviders
                : (pkg.Model.FallbackOrder is { Count: > 0 } fb ? fb : []),
        };
    }

    private static IReadOnlyList<string> MergeOrdinalStrings(
        IReadOnlyList<string> first,
        IReadOnlyList<string> second)
    {
        if (first.Count == 0)
        {
            return second;
        }

        if (second.Count == 0)
        {
            return first;
        }

        List<string> merged = new(first.Count + second.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string value in first)
        {
            if (seen.Add(value))
            {
                merged.Add(value);
            }
        }

        foreach (string value in second)
        {
            if (seen.Add(value))
            {
                merged.Add(value);
            }
        }

        return merged;
    }

    private static IReadOnlyList<ToolchainSpec> MergeToolchains(
        IReadOnlyList<ToolchainSpec> first,
        IReadOnlyList<ToolchainSpec> second)
    {
        if (first.Count == 0)
        {
            return second;
        }

        if (second.Count == 0)
        {
            return first;
        }

        List<ToolchainSpec> merged = new(first.Count + second.Count);
        HashSet<ToolchainSpec> seen = [];
        foreach (ToolchainSpec spec in first)
        {
            if (seen.Add(spec))
            {
                merged.Add(spec);
            }
        }

        foreach (ToolchainSpec spec in second)
        {
            if (seen.Add(spec))
            {
                merged.Add(spec);
            }
        }

        return merged;
    }

    private static async Task<WorkItem> ApplyStepOwnershipEnrichmentAsync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider timeProvider,
        NatsRunCoordinatorOptions? options,
        RunId runId,
        ulong sequence,
        int index,
        WorkItem item,
        BehaviorEffect effect,
        CancellationToken ct)
    {
        if (effect is SpawnAgentEffect spawn && IsWarmSessionMode(spawn.SessionMode) && item.PreferredWorkerId is null)
        {
            NatsRunStepOwnershipRecord? owner = await TryGetStepOwnershipAsync(
                provisioner, subjects, serializer, runId, spawn.NodeId, ct).ConfigureAwait(false);
            if (owner is null || string.IsNullOrWhiteSpace(owner.OwnerWorkerId))
            {
                return item;
            }

            TimeSpan warmWindow = options?.WarmAffinityCacheWindow ?? TimeSpan.FromMinutes(5);
            return item with
            {
                PreferredWorkerId = new WorkerId(owner.OwnerWorkerId),
                RoutingMode = item.RoutingMode == RoutingMode.StrictHost ? RoutingMode.StrictHost : RoutingMode.HostAffinity,
                Lane = WorkPriorityLane.P1InFlightAndWarmForks,
                CacheWarmUntilUtc = item.CacheWarmUntilUtc ?? (warmWindow > TimeSpan.Zero ? timeProvider.GetUtcNow() + warmWindow : null),
            };
        }

        if (effect is CancelAgentEffect cancel)
        {
            NatsRunStepOwnershipRecord? owner = await TryGetStepOwnershipAsync(
                provisioner, subjects, serializer, runId, cancel.NodeId, ct).ConfigureAwait(false);
            if (owner is null)
            {
                return item;
            }

            string payloadJson = WorkItemPayloadSerializer.Serialize(new CancelAgentWorkPayload(
                runId.Value, sequence, index, cancel.NodeId, cancel.Reason, owner.SessionId, owner.OwnerWorkerId));
            return item with
            {
                RoutingMode = item.RoutingMode == RoutingMode.StrictHost ? RoutingMode.StrictHost : RoutingMode.HostAffinity,
                PreferredWorkerId = item.PreferredWorkerId
                    ?? (!string.IsNullOrWhiteSpace(owner.OwnerWorkerId) ? new WorkerId(owner.OwnerWorkerId) : null),
                PayloadJson = payloadJson,
            };
        }

        return item;
    }

    private static bool IsWarmSessionMode(string? sessionMode) =>
        string.Equals(sessionMode, "resume", StringComparison.OrdinalIgnoreCase)
        || string.Equals(sessionMode, "fork", StringComparison.OrdinalIgnoreCase);

    private static async Task<WorkItem> ApplyCustomEnricherAsync(
        WorkItem item,
        BehaviorEffect effect,
        Func<WorkItem, BehaviorEffect, CancellationToken, ValueTask<WorkItem>>? enricher,
        CancellationToken ct)
    {
        if (enricher is null)
        {
            return item;
        }

        return await enricher(item, effect, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("WorkItemEnricher returned null.");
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
