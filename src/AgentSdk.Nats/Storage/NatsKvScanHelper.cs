using AgentSdk.Abstractions.Serialization;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// Performs single-pass JetStream KV snapshots via <c>WatchAsync</c> with <c>OnNoData</c>
/// instead of N+1 <c>GetKeysAsync</c> + <c>GetEntryAsync</c> loops.
/// </summary>
internal static class NatsKvScanHelper
{
    private static readonly NatsKVWatchOpts SnapshotWatchOpts = new()
    {
        IgnoreDeletes = false,
        OnNoData = static _ => ValueTask.FromResult(true),
    };

    /// <summary>
    /// Reads all live <c>Put</c> entries matching optional <paramref name="filters"/> in a single watch pass
    /// and deserializes each value with <paramref name="serializer"/>.
    /// </summary>
    internal static async Task<List<(string Key, ulong Revision, T Value)>> ReadAllAsync<T>(
        INatsKVStore store,
        IAgentSerializer serializer,
        IReadOnlyList<string>? filters = null,
        CancellationToken ct = default)
    {
        List<(string Key, ulong Revision, T Value)> results = [];
        await ScanAsync(
            store,
            entry =>
            {
                if (entry.Operation != NatsKVOperation.Put || entry.Value.IsEmpty)
                {
                    return;
                }

                results.Add((entry.Key, entry.Revision, serializer.Deserialize<T>(entry.Value.Span)));
            },
            filters,
            ct).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Streams all live entries matching optional <paramref name="filters"/> in a single watch pass
    /// into <paramref name="onEntry"/>.
    /// </summary>
    internal static async Task ScanAsync(
        INatsKVStore store,
        Action<NatsKVEntry<ReadOnlyMemory<byte>>> onEntry,
        IReadOnlyList<string>? filters = null,
        CancellationToken ct = default)
    {
        try
        {
            IAsyncEnumerable<NatsKVEntry<ReadOnlyMemory<byte>>> stream = filters is { Count: > 0 }
                ? store.WatchAsync(filters, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, SnapshotWatchOpts, ct)
                : store.WatchAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, SnapshotWatchOpts, ct);

            await foreach (NatsKVEntry<ReadOnlyMemory<byte>> entry in stream.ConfigureAwait(false))
            {
                onEntry(entry);
                if (entry.Delta == 0)
                {
                    break;
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            // Bucket is empty or no keys matched the filter.
        }
    }
}
