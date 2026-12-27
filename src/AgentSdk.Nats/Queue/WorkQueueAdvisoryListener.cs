using System.Globalization;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Queue;

internal sealed class WorkQueueAdvisoryListener(
    INatsConnection connection,
    NatsFabricProvisioner provisioner,
    SubjectRegistry subjects,
    IAgentSerializer serializer,
    TimeProvider timeProvider,
    Action<DeadLetterAdvisory>? onDeadLetter,
    Func<CancellationToken, Task<INatsKVStore>> getMetaStoreAsync,
    Func<ulong, string> itemMetaKeyFactory) : IAsyncDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _task;
    private int _started;

    public async Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken loopCt = _cts.Token;

        INatsSub<byte[]> sub = await connection
            .SubscribeCoreAsync(
                subjects.MaxDeliveriesAdvisorySubject(),
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: ct)
            .ConfigureAwait(false);
        await connection.PingAsync(ct).ConfigureAwait(false);

        _task = BackgroundTaskRunner.RunDetached(() => RunLoopAsync(sub, loopCt));
    }

    public async Task RecordDeadLetterAsync(DeadLetterAdvisory advisory, ulong streamSeq, CancellationToken ct)
    {
        INatsKVStore meta = await getMetaStoreAsync(ct).ConfigureAwait(false);
        string key = string.Create(CultureInfo.InvariantCulture, $"dlq.{SubjectRegistry.SanitizeToken(advisory.Item.Id)}-{streamSeq}");
        ReadOnlyMemory<byte> bytes = serializer.Serialize(advisory);
        await meta.PutAsync(key, bytes, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_task is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // Awaiting our own background advisory listener task during shutdown.
                await _task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        _cts?.Dispose();
    }

    private async Task RunLoopAsync(INatsSub<byte[]> sub, CancellationToken ct)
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
            advisory = serializer.Deserialize<NatsJsMaxDeliverAdvisory>(payload);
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
            advisory.Timestamp ?? timeProvider.GetUtcNow());

        await RecordDeadLetterAsync(dlq, advisory.StreamSeq, ct).ConfigureAwait(false);

        if (advisory.StreamSeq > 0)
        {
            try
            {
                await provisioner.JetStream
                    .DeleteMessageAsync(
                        subjects.WorkQueueStream,
                        new StreamMsgDeleteRequest { Seq = advisory.StreamSeq },
                        ct)
                    .ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (ex.Error.Code == 404)
            {
                // Already deleted or purged.
            }
        }

        onDeadLetter?.Invoke(dlq);
    }

    private async Task<WorkItem> LoadItemMetadataOrFallbackAsync(ulong streamSeq, CancellationToken ct)
    {
        if (streamSeq > 0)
        {
            INatsKVStore meta = await getMetaStoreAsync(ct).ConfigureAwait(false);
            (WorkItem? item, _, bool found) = await NatsKvCasHelper
                .TryReadEntryAsync<WorkItem>(meta, itemMetaKeyFactory(streamSeq), serializer, ct)
                .ConfigureAwait(false);
            if (found && item is not null)
            {
                return item;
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
}
