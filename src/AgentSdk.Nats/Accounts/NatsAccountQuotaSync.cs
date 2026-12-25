using System.Collections.Concurrent;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Accounts;

/// <summary>
/// Synchronizes monotonic quota cooldown records under <c>quota.&lt;provider&gt;.&lt;accountId&gt;</c>
/// in <c>&lt;P&gt;_META</c> into a local <see cref="IAccountPool"/> while suppressing self-echoes
/// so backoff levels never re-increment on a node's own writes.
/// </summary>
public sealed class NatsAccountQuotaSync : IAsyncDisposable
{
    private const int WrongLastSequenceErrCode = 10071;
    private const int MaxCasAttempts = 5;
    private const string QuotaWildcard = "quota.>";

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAccountPool _accountPool;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ulong> _lastRevisions = new(StringComparer.Ordinal);

    private readonly Lock _watchGate = new();
    private CancellationTokenSource? _watchCts;
    private Task? _watchTask;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsAccountQuotaSync"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning KV context.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="accountPool">Local account pool receiving remote quota cooldown updates.</param>
    /// <param name="serializer">AOT-safe wire serializer for <see cref="NatsQuotaRecord"/>.</param>
    /// <param name="timeProvider">Optional time provider supplying UTC timestamps.</param>
    public NatsAccountQuotaSync(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAccountPool accountPool,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(accountPool);
        ArgumentNullException.ThrowIfNull(serializer);

        _provisioner = provisioner;
        _subjects = subjects;
        _accountPool = accountPool;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Builds the sanitized quota key matching <c>NatsWorkQueue</c> conventions.</summary>
    public static string QuotaKey(AgentProviderId provider, AccountId accountId) =>
        string.Concat(
            "quota.",
            SubjectRegistry.SanitizeToken(provider.Value),
            ".",
            SubjectRegistry.SanitizeToken(accountId.Value));

    /// <summary>
    /// Performs a monotonic compare-and-swap update for <c>quota.&lt;provider&gt;.&lt;accountId&gt;</c>
    /// in <c>&lt;P&gt;_META</c>, succeeding only when <paramref name="resetsAtUtc"/> is strictly later
    /// than both the current clock and any persisted reset timestamp.
    /// </summary>
    /// <param name="provider">Harness provider identifier.</param>
    /// <param name="accountId">Account slot identifier.</param>
    /// <param name="resetsAtUtc">Absolute UTC timestamp when the quota cooldown resets.</param>
    /// <param name="applyLocally">When <see langword="true"/>, applies the cooldown to the local pool once.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether a newer cooldown was persisted and the resulting or observed KV revision.</returns>
    public async Task<(bool Updated, ulong Revision)> TryPublishQuotaCooldownAsync(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset resetsAtUtc,
        bool applyLocally = false,
        CancellationToken ct = default)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (resetsAtUtc <= now)
        {
            return (false, 0);
        }

        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = QuotaKey(provider, accountId);
        NatsQuotaRecord next = new(provider.Value, accountId.Value, resetsAtUtc, now);
        byte[] payload = _serializer.Serialize(next).ToArray();

        (bool updated, ulong revision) = await TryCasQuotaRecordAsync(store, key, payload, resetsAtUtc, ct)
            .ConfigureAwait(false);
        if (updated && applyLocally)
        {
            ApplyCooldownIfMonotonic(provider, accountId, resetsAtUtc, "local-quota-publish");
        }

        return (updated, revision);
    }

    /// <summary>
    /// Deletes <c>quota.&lt;provider&gt;.&lt;accountId&gt;</c> from <c>&lt;P&gt;_META</c> and records
    /// the revision to suppress the self-echo.
    /// </summary>
    public async Task ClearQuotaAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        string key = QuotaKey(provider, accountId);
        await store.DeleteAsync(key, cancellationToken: ct).ConfigureAwait(false);

        NatsResult<NatsKVEntry<byte[]>> entry = await store
            .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);
        if (entry.Success && entry.Value.Revision > 0)
        {
            _ = TryAdvanceRevision(key, entry.Value.Revision);
        }
    }

    /// <summary>
    /// Loads all currently persisted <c>quota.&gt;</c> records from <c>&lt;P&gt;_META</c> into the local pool.
    /// </summary>
    public async Task LoadAllAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        try
        {
            await foreach (string key in store.GetKeysAsync([QuotaWildcard], cancellationToken: ct).ConfigureAwait(false))
            {
                NatsResult<NatsKVEntry<byte[]>> entry = await store
                    .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                    .ConfigureAwait(false);
                if (entry.Success)
                {
                    ApplyEntry(entry.Value);
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            // No quota records exist yet.
        }
    }

    /// <summary>
    /// Starts a continuous background watcher over <c>quota.&gt;</c> on <c>&lt;P&gt;_META</c>
    /// (<c>OnNoData</c> always returns <see langword="false"/> so watching never terminates after snapshot).
    /// </summary>
    /// <param name="ct">Cancellation token stopping the watch loop.</param>
    public async Task StartWatchingAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        using (_watchGate.EnterScope())
        {
            if (_watchTask is not null)
            {
                return;
            }

            _watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken watchToken = _watchCts.Token;
            _watchTask = Task.Run(() => RunWatchLoopAsync(store, watchToken), CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        using (_watchGate.EnterScope())
        {
            cts = _watchCts;
            task = _watchTask;
            _watchCts = null;
            _watchTask = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (task is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // Awaiting our own background quota watch task during disposal.
                await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();
    }

    private async Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);

    private async Task<(bool Updated, ulong Revision)> TryCasQuotaRecordAsync(
        INatsKVStore store,
        string key,
        byte[] payload,
        DateTimeOffset candidateResetsAtUtc,
        CancellationToken ct)
    {
        ulong lastRevision = 0;
        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            NatsResult<NatsKVEntry<byte[]>> existing = await store
                .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            ulong expectedRevision = existing.Success ? existing.Value.Revision : 0;
            lastRevision = expectedRevision;

            if (IsExistingNotOlder(existing, candidateResetsAtUtc))
            {
                _ = TryAdvanceRevision(key, expectedRevision);
                return (false, expectedRevision);
            }

            (bool saved, ulong newRevision) = await TryWriteCasAsync(store, key, payload, expectedRevision, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                _ = TryAdvanceRevision(key, newRevision);
                return (true, newRevision);
            }
        }

        return (false, lastRevision);
    }

    private bool IsExistingNotOlder(NatsResult<NatsKVEntry<byte[]>> existing, DateTimeOffset candidateResetsAtUtc)
    {
        if (!existing.Success
            || existing.Value.Operation != NatsKVOperation.Put
            || existing.Value.Value is not { Length: > 0 } bytes)
        {
            return false;
        }

        NatsQuotaRecord current = _serializer.Deserialize<NatsQuotaRecord>(bytes);
        return current.ResetsAtUtc >= candidateResetsAtUtc;
    }

    private static async Task<(bool Saved, ulong Revision)> TryWriteCasAsync(
        INatsKVStore store,
        string key,
        byte[] payload,
        ulong expectedRevision,
        CancellationToken ct)
    {
        try
        {
            ulong revision = expectedRevision == 0
                ? await store.CreateAsync(key, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false)
                : await store.UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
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
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            return (false, 0);
        }
    }

    private async Task RunWatchLoopAsync(INatsKVStore store, CancellationToken ct)
    {
        // Returning false from OnNoData is mandatory so the watch continues after the initial snapshot.
        NatsKVWatchOpts opts = new()
        {
            OnNoData = static _ => ValueTask.FromResult(false),
        };

        try
        {
            await foreach (NatsKVEntry<byte[]> entry in store
                .WatchAsync(QuotaWildcard, NatsRawSerializer<byte[]>.Default, opts, ct)
                .ConfigureAwait(false))
            {
                ApplyEntry(entry);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void ApplyEntry(NatsKVEntry<byte[]> entry)
    {
        if (!TryAdvanceRevision(entry.Key, entry.Revision))
        {
            return;
        }

        if (entry.Operation != NatsKVOperation.Put || entry.Value is not { Length: > 0 } bytes)
        {
            return;
        }

        NatsQuotaRecord record = _serializer.Deserialize<NatsQuotaRecord>(bytes);
        ApplyCooldownIfMonotonic(
            new AgentProviderId(record.Provider),
            new AccountId(record.AccountId),
            record.ResetsAtUtc,
            "nats-quota-sync");
    }

    private void ApplyCooldownIfMonotonic(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset resetsAtUtc,
        string reason)
    {
        if (resetsAtUtc <= _timeProvider.GetUtcNow())
        {
            return;
        }

        AccountPoolEntry? existing = FindPoolEntry(provider, accountId);
        if (existing?.Cooldown is { } cooldown && cooldown.BlockedUntilUtc >= resetsAtUtc)
        {
            return;
        }

        _accountPool.MarkCooldown(provider, accountId, resetsAtUtc, reason);
    }

    private AccountPoolEntry? FindPoolEntry(AgentProviderId provider, AccountId accountId)
    {
        IReadOnlyList<AccountPoolEntry> snapshot = _accountPool.GetSnapshot(provider);
        for (int i = 0; i < snapshot.Count; i++)
        {
            AccountPoolEntry entry = snapshot[i];
            if (entry.AccountId == accountId)
            {
                return entry;
            }
        }

        return null;
    }

    private bool TryAdvanceRevision(string key, ulong revision)
    {
        if (revision == 0)
        {
            return false;
        }

        while (true)
        {
            if (_lastRevisions.TryGetValue(key, out ulong existing))
            {
                if (revision <= existing)
                {
                    return false;
                }

                if (_lastRevisions.TryUpdate(key, revision, existing))
                {
                    return true;
                }
            }
            else if (_lastRevisions.TryAdd(key, revision))
            {
                return true;
            }
        }
    }
}
