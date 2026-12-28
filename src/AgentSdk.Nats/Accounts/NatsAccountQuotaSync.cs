using System.Collections.Concurrent;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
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
    private const int MaxCasAttempts = 5;
    private const string QuotaWildcard = "quota.>";

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAccountPool _accountPool;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly RevisionTracker _revisions = new();
    private readonly Lock _applyGate = new();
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
        ReadOnlyMemory<byte> payload = _serializer.Serialize(next);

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

        NatsResult<NatsKVEntry<ReadOnlyMemory<byte>>> entry = await NatsKvCasHelper
            .TryReadRawEntryAsync(store, key, ct)
            .ConfigureAwait(false);
        if (entry.Success && entry.Value.Revision > 0)
        {
            _ = _revisions.TryAdvance(key, entry.Value.Revision);
        }
    }

    /// <summary>
    /// Loads all currently persisted <c>quota.&gt;</c> records from <c>&lt;P&gt;_META</c> into the local pool.
    /// </summary>
    public async Task LoadAllAsync(CancellationToken ct = default)
    {
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        await NatsKvScanHelper
            .ScanAsync(store, ApplyEntry, [QuotaWildcard], ct)
            .ConfigureAwait(false);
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
            _watchTask = BackgroundTaskRunner.RunDetached(() => RunWatchLoopAsync(store, watchToken));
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
        ReadOnlyMemory<byte> payload,
        DateTimeOffset candidateResetsAtUtc,
        CancellationToken ct)
    {
        ulong lastRevision = 0;
        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (NatsQuotaRecord? current, ulong revision, bool found) = await NatsKvCasHelper
                .TryReadEntryAsync<NatsQuotaRecord>(store, key, _serializer, ct)
                .ConfigureAwait(false);
            ulong expectedRevision = found ? revision : 0;
            lastRevision = revision;

            if (found && current is not null && current.ResetsAtUtc >= candidateResetsAtUtc)
            {
                _ = _revisions.TryAdvance(key, revision);
                return (false, revision);
            }

            (bool saved, ulong newRevision) = await NatsKvCasHelper
                .TryWriteCasAsync(store, key, payload, expectedRevision, ct)
                .ConfigureAwait(false);
            if (saved)
            {
                _ = _revisions.TryAdvance(key, newRevision);
                return (true, newRevision);
            }
        }

        return (false, lastRevision);
    }

    private Task RunWatchLoopAsync(INatsKVStore store, CancellationToken ct) =>
        NatsKvWatchRunner.RunAsync(
            store,
            (entry, _) =>
            {
                ApplyEntry(entry);
                return ValueTask.CompletedTask;
            },
            [QuotaWildcard],
            onRehydrate: LoadAllAsync,
            ct);

    private void ApplyEntry(NatsKVEntry<ReadOnlyMemory<byte>> entry)
    {
        if (!_revisions.TryAdvance(entry.Key, entry.Revision))
        {
            return;
        }

        if (entry.Operation != NatsKVOperation.Put || entry.Value.IsEmpty)
        {
            return;
        }

        NatsQuotaRecord record = _serializer.Deserialize<NatsQuotaRecord>(entry.Value.Span);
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
        using (_applyGate.EnterScope())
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
}
