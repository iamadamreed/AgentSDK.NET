using AgentSdk.Nats.Telemetry;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// Supervises a continuous JetStream KV watch loop with automatic reconnect/backoff via
/// <see cref="SupervisedNatsSubscriptionLoop"/>.
/// </summary>
internal static class NatsKvWatchRunner
{
    private static readonly NatsKVWatchOpts ContinuousWatchOpts = new()
    {
        OnNoData = static _ => ValueTask.FromResult(false),
    };

    /// <summary>
    /// Runs a supervised continuous KV watch loop until <paramref name="ct"/> is cancelled.
    /// </summary>
    internal static Task RunAsync(
        INatsKVStore store,
        Func<NatsKVEntry<ReadOnlyMemory<byte>>, CancellationToken, ValueTask> onEntry,
        IReadOnlyList<string>? filters = null,
        Func<CancellationToken, Task>? onRehydrate = null,
        CancellationToken ct = default)
    {
        SupervisedNatsSubscriptionLoop supervisor = new();
        return supervisor.RunAsync(
            async loopCt =>
            {
                IAsyncEnumerable<NatsKVEntry<ReadOnlyMemory<byte>>> stream = filters is { Count: > 0 }
                    ? store.WatchAsync(filters, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ContinuousWatchOpts, loopCt)
                    : store.WatchAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ContinuousWatchOpts, loopCt);

                await foreach (NatsKVEntry<ReadOnlyMemory<byte>> entry in stream.ConfigureAwait(false))
                {
                    await onEntry(entry, loopCt).ConfigureAwait(false);
                }
            },
            onRehydrate,
            onRetryScheduled: null,
            ct);
    }
}
