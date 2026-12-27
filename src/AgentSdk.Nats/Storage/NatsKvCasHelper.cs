using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Serialization;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// Shared internal helpers for JetStream KV compare-and-swap reads, writes, and update loops.
/// </summary>
internal static class NatsKvCasHelper
{
    internal const int WrongLastSequenceErrCode = 10071;

    /// <summary>Returns <see langword="true"/> when a JetStream API error represents a wrong-last-sequence CAS conflict.</summary>
    internal static bool IsWrongLastSequence(int? errCode, string? message) =>
        errCode == WrongLastSequenceErrCode
        || (message?.Contains("wrong last sequence", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Returns <see langword="true"/> when <paramref name="ex"/> represents a wrong-last-sequence conflict.</summary>
    internal static bool IsWrongLastSequence(NatsJSApiException ex) =>
        ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode;

    /// <summary>
    /// Reads and deserializes the current <c>Put</c> entry at <paramref name="key"/> without throwing for missing or deleted keys.
    /// </summary>
    internal static async Task<(T? Value, ulong Revision, bool Found)> TryReadEntryAsync<T>(
        INatsKVStore store,
        string key,
        IAgentSerializer serializer,
        CancellationToken ct = default)
        where T : class
    {
        NatsResult<NatsKVEntry<T>> entry = await store
            .TryGetEntryAsync(key, revision: 0, AgentNatsSerializer<T>.GetOrCreate(serializer), ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is null)
        {
            return (null, entry.Success ? entry.Value.Revision : 0UL, false);
        }

        return (entry.Value.Value, entry.Value.Revision, true);
    }

    /// <summary>
    /// Reads raw bytes and revision metadata at <paramref name="key"/> without throwing for missing or deleted keys.
    /// </summary>
    internal static async Task<NatsResult<NatsKVEntry<ReadOnlyMemory<byte>>>> TryReadRawEntryAsync(
        INatsKVStore store,
        string key,
        CancellationToken ct = default) =>
        await store
            .TryGetEntryAsync(key, revision: 0, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Attempts a single KV create (when <paramref name="expectedRevision"/> is <c>0</c>) or revision-checked update.
    /// Returns <c>(false, 0)</c> on CAS conflict.
    /// </summary>
    internal static async Task<(bool Saved, ulong Revision)> TryWriteCasAsync(
        INatsKVStore store,
        string key,
        ReadOnlyMemory<byte> payload,
        ulong expectedRevision,
        CancellationToken ct = default)
    {
        try
        {
            ulong revision = expectedRevision == 0
                ? await store.CreateAsync(key, payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct).ConfigureAwait(false)
                : await store.UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct).ConfigureAwait(false);
            return (true, revision);
        }
        catch (NatsKVCreateException)
        {
            return (false, 0);
        }
        catch (NatsKVWrongLastRevisionException)
        {
            return (false, 0);
        }
        catch (NatsJSApiException ex) when (IsWrongLastSequence(ex))
        {
            return (false, 0);
        }
    }

    /// <summary>
    /// Attempts a single typed KV create (when <paramref name="expectedRevision"/> is <c>0</c>) or revision-checked update.
    /// Returns <c>(false, 0)</c> on CAS conflict.
    /// </summary>
    internal static async Task<(bool Saved, ulong Revision)> TryWriteCasAsync<T>(
        INatsKVStore store,
        string key,
        T value,
        IAgentSerializer serializer,
        ulong expectedRevision,
        CancellationToken ct = default)
        where T : class
    {
        AgentNatsSerializer<T> natsSerializer = AgentNatsSerializer<T>.GetOrCreate(serializer);
        try
        {
            ulong revision = expectedRevision == 0
                ? await store.CreateAsync(key, value, natsSerializer, ct).ConfigureAwait(false)
                : await store.UpdateAsync(key, value, expectedRevision, natsSerializer, ct).ConfigureAwait(false);
            return (true, revision);
        }
        catch (NatsKVCreateException)
        {
            return (false, 0);
        }
        catch (NatsKVWrongLastRevisionException)
        {
            return (false, 0);
        }
        catch (NatsJSApiException ex) when (IsWrongLastSequence(ex))
        {
            return (false, 0);
        }
    }

    /// <summary>
    /// Executes a bounded optimistic CAS read-modify-write loop over <paramref name="key"/>.
    /// The <paramref name="transform"/> delegate returns <see langword="null"/> to abort without writing.
    /// </summary>
    internal static async Task<(bool Saved, T? Value, ulong Revision)> UpdateCasAsync<T>(
        INatsKVStore store,
        string key,
        IAgentSerializer serializer,
        int maxAttempts,
        Func<T?, ulong, T?> transform,
        CancellationToken ct = default)
        where T : class
    {
        ulong lastRevision = 0;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            (T? current, ulong revision, bool found) = await TryReadEntryAsync<T>(store, key, serializer, ct)
                .ConfigureAwait(false);
            lastRevision = revision;

            ulong expectedRevision = found ? revision : 0UL;
            T? next = transform(found ? current : null, expectedRevision);
            if (next is null)
            {
                return (false, current, lastRevision);
            }

            (bool saved, ulong newRevision) = await TryWriteCasAsync(store, key, next, serializer, expectedRevision, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                return (true, next, newRevision);
            }
        }

        return (false, null, lastRevision);
    }
}
