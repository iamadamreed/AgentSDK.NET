using System.Collections.Concurrent;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Accounts;

/// <summary>
/// Distributed single-flight <see cref="IOAuthRefreshCoordinator"/> backed by <see cref="NatsLeaseManager"/>
/// (<c>oauth.lock.&lt;provider&gt;.&lt;accountId&gt;</c> on <c>&lt;P&gt;_LEASES</c>) and persistent fail-closed
/// unknown-outcome latches (<c>oauth.unknown.&lt;provider&gt;.&lt;accountId&gt;</c> on <c>&lt;P&gt;_META</c>).
/// </summary>
public sealed class NatsOAuthRefreshCoordinator : IOAuthRefreshCoordinator
{
    private static readonly TimeSpan DefaultLockTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultLockWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(50);

    private readonly IAccountCredentialStore _credentialStore;
    private readonly NatsLeaseManager _leaseManager;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly string _ownerId;
    private readonly TimeSpan _lockTtl;
    private readonly TimeSpan _lockWaitTimeout;
    private readonly TimeSpan _pollInterval;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _pendingResets = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of <see cref="NatsOAuthRefreshCoordinator"/>.
    /// </summary>
    /// <param name="credentialStore">Credential store used for reads and optimistic-concurrency commits.</param>
    /// <param name="leaseManager">Distributed lease manager operating on <c>&lt;P&gt;_LEASES</c>.</param>
    /// <param name="provisioner">Fabric provisioner owning KV context for <c>&lt;P&gt;_META</c>.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for lock and latch records.</param>
    /// <param name="ownerId">Identifier of this worker/coordinator instance.</param>
    /// <param name="timeProvider">Optional time provider supplying UTC timestamps.</param>
    /// <param name="lockTtl">Optional distributed refresh lock TTL (defaults to 30 seconds).</param>
    /// <param name="lockWaitTimeout">Optional maximum time spent waiting on contention (defaults to 30 seconds).</param>
    /// <param name="pollInterval">Optional polling interval while contended (defaults to 50 milliseconds).</param>
    public NatsOAuthRefreshCoordinator(
        IAccountCredentialStore credentialStore,
        NatsLeaseManager leaseManager,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        string? ownerId = null,
        TimeProvider? timeProvider = null,
        TimeSpan? lockTtl = null,
        TimeSpan? lockWaitTimeout = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(credentialStore);
        ArgumentNullException.ThrowIfNull(leaseManager);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _credentialStore = credentialStore;
        _leaseManager = leaseManager;
        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _ownerId = string.IsNullOrWhiteSpace(ownerId) ? $"oauth-{Guid.NewGuid():N}" : ownerId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lockTtl = lockTtl ?? DefaultLockTtl;
        _lockWaitTimeout = lockWaitTimeout ?? DefaultLockWaitTimeout;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <summary>Builds the sanitized persistent unknown-outcome latch key stored in <c>&lt;P&gt;_META</c>.</summary>
    public static string UnknownLatchKey(AgentProviderId provider, AccountId accountId) =>
        string.Concat(
            "oauth.unknown.",
            SubjectRegistry.SanitizeToken(provider.Value),
            ".",
            SubjectRegistry.SanitizeToken(accountId.Value));

    /// <inheritdoc />
    public async Task<OAuthRefreshResult> RefreshSingleFlightAsync(
        AgentProviderId provider,
        AccountId accountId,
        Func<AccountAuthMaterial?, CancellationToken, Task<OAuthRefreshResult>> refreshAction,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(refreshAction);

        string latchKey = UnknownLatchKey(provider, accountId);
        await FlushPendingResetAsync(latchKey, ct).ConfigureAwait(false);

        if (await TryGetUnknownLatchAsync(latchKey, ct).ConfigureAwait(false) is { } preLatch)
        {
            return CreateUnknownResult(preLatch);
        }

        AccountAuthMaterial? entryMaterial = await _credentialStore.ResolveAsync(provider, accountId, ct)
            .ConfigureAwait(false);
        string? entryVersion = entryMaterial?.VersionTag;

        string lockKey = NatsLeaseManager.OAuthLockKey(provider, accountId);
        (bool acquired, ulong lockRevision, OAuthRefreshResult? earlyResult) =
            await AcquireLockOrAdoptAsync(provider, accountId, lockKey, latchKey, entryVersion, ct)
                .ConfigureAwait(false);
        if (!acquired)
        {
            return earlyResult!;
        }

        try
        {
            return await ExecuteUnderLockAsync(provider, accountId, latchKey, entryVersion, refreshAction, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            await ReleaseLockQuietlyAsync(lockKey, lockRevision).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Clears the local fail-closed latch immediately and schedules deletion of the persistent
    /// <c>&lt;P&gt;_META</c> latch without blocking. Prefer <see cref="ResetUnknownOutcomeAsync"/>
    /// when callers need durable confirmation before returning.
    /// </remarks>
    public void ResetUnknownOutcome(AgentProviderId provider, AccountId accountId)
    {
        string latchKey = UnknownLatchKey(provider, accountId);
        DateTimeOffset resetAt = _timeProvider.GetUtcNow();
        _pendingResets[latchKey] = resetAt;
        _ = ClearUnknownLatchBestEffortAsync(latchKey, resetAt);
    }

    /// <summary>
    /// Clears the persistent <c>&lt;P&gt;_META</c> unknown-outcome latch for the specified account.
    /// </summary>
    public async Task ResetUnknownOutcomeAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        string latchKey = UnknownLatchKey(provider, accountId);
        _pendingResets.TryRemove(latchKey, out _);
        await DeleteUnknownLatchAsync(latchKey, ct).ConfigureAwait(false);
    }

    private async Task<(bool Acquired, ulong Revision, OAuthRefreshResult? EarlyResult)> AcquireLockOrAdoptAsync(
        AgentProviderId provider,
        AccountId accountId,
        string lockKey,
        string latchKey,
        string? entryVersion,
        CancellationToken ct)
    {
        DateTimeOffset deadline = _timeProvider.GetUtcNow() + _lockWaitTimeout;
        NatsOAuthLockRecord lockRecord = new(provider.Value, accountId.Value, _ownerId, entryVersion, _timeProvider.GetUtcNow());
        string metadataJson = System.Text.Encoding.UTF8.GetString(_serializer.Serialize(lockRecord).Span);

        while (true)
        {
            (bool acquired, _, ulong revision) = await _leaseManager
                .TryAcquireAsync(lockKey, _ownerId, _lockTtl, metadataJson, ct)
                .ConfigureAwait(false);
            if (acquired)
            {
                return (true, revision, null);
            }

            OAuthRefreshResult? contentionOutcome = await CheckLatchOrRotatedAsync(provider, accountId, latchKey, entryVersion, ct)
                .ConfigureAwait(false);
            if (contentionOutcome is not null)
            {
                return (false, 0, contentionOutcome);
            }

            if (_timeProvider.GetUtcNow() >= deadline)
            {
                return (false, 0, new OAuthRefreshResult(
                    OAuthRefreshStatus.PreWireFailed,
                    Material: null,
                    ErrorMessage: "Timed out waiting for distributed OAuth refresh lock."));
            }

            await Task.Delay(_pollInterval, _timeProvider, ct).ConfigureAwait(false);
        }
    }

    private async Task<OAuthRefreshResult?> CheckLatchOrRotatedAsync(
        AgentProviderId provider,
        AccountId accountId,
        string latchKey,
        string? entryVersion,
        CancellationToken ct)
    {
        if (await TryGetUnknownLatchAsync(latchKey, ct).ConfigureAwait(false) is { } latch)
        {
            return CreateUnknownResult(latch);
        }

        AccountAuthMaterial? latest = await _credentialStore.ResolveAsync(provider, accountId, ct)
            .ConfigureAwait(false);
        if (HasVersionAdvanced(entryVersion, latest))
        {
            return new OAuthRefreshResult(OAuthRefreshStatus.AdoptedExisting, latest);
        }

        return null;
    }

    private async Task<OAuthRefreshResult> ExecuteUnderLockAsync(
        AgentProviderId provider,
        AccountId accountId,
        string latchKey,
        string? entryVersion,
        Func<AccountAuthMaterial?, CancellationToken, Task<OAuthRefreshResult>> refreshAction,
        CancellationToken ct)
    {
        if (await TryGetUnknownLatchAsync(latchKey, ct).ConfigureAwait(false) is { } latch)
        {
            return CreateUnknownResult(latch);
        }

        AccountAuthMaterial? current = await _credentialStore.ResolveAsync(provider, accountId, ct)
            .ConfigureAwait(false);
        if (HasVersionAdvanced(entryVersion, current))
        {
            return new OAuthRefreshResult(OAuthRefreshStatus.AdoptedExisting, current);
        }

        OAuthRefreshResult result = await refreshAction(current, ct).ConfigureAwait(false);
        return await ProcessRefreshResultAsync(provider, accountId, latchKey, current, result, ct)
            .ConfigureAwait(false);
    }

    private async Task<OAuthRefreshResult> ProcessRefreshResultAsync(
        AgentProviderId provider,
        AccountId accountId,
        string latchKey,
        AccountAuthMaterial? current,
        OAuthRefreshResult result,
        CancellationToken ct)
    {
        if (result.Status == OAuthRefreshStatus.OutcomeUnknown)
        {
            string reason = result.ErrorMessage ?? "OAuth refresh outcome is unknown.";
            await PersistUnknownLatchAsync(provider, accountId, latchKey, reason, ct).ConfigureAwait(false);
            return result;
        }

        if (result.Status != OAuthRefreshStatus.Refreshed || result.Material is null)
        {
            return result;
        }

        bool committed = await _credentialStore.TryCommitRefreshedAsync(result.Material, current?.VersionTag, ct)
            .ConfigureAwait(false);
        if (committed)
        {
            AccountAuthMaterial? persisted = await _credentialStore.ResolveAsync(provider, accountId, ct)
                .ConfigureAwait(false);
            return new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, persisted ?? result.Material);
        }

        AccountAuthMaterial? latest = await _credentialStore.ResolveAsync(provider, accountId, ct)
            .ConfigureAwait(false);
        return latest is not null
            ? new OAuthRefreshResult(OAuthRefreshStatus.AdoptedExisting, latest)
            : new OAuthRefreshResult(
                OAuthRefreshStatus.PreWireFailed,
                Material: null,
                ErrorMessage: "Failed to commit refreshed credentials due to a concurrent update.");
    }

    private async Task<string?> TryGetUnknownLatchAsync(string latchKey, CancellationToken ct)
    {
        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        NatsResult<NatsKVEntry<byte[]>> entry = await store
            .TryGetEntryAsync<byte[]>(latchKey, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);
        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return null;
        }

        NatsOAuthUnknownLatchRecord record = _serializer.Deserialize<NatsOAuthUnknownLatchRecord>(bytes);
        return record.Reason;
    }

    private async Task PersistUnknownLatchAsync(
        AgentProviderId provider,
        AccountId accountId,
        string latchKey,
        string reason,
        CancellationToken ct)
    {
        NatsOAuthUnknownLatchRecord record = new(
            provider.Value,
            accountId.Value,
            reason,
            _ownerId,
            _timeProvider.GetUtcNow());
        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        byte[] payload = _serializer.Serialize(record).ToArray();
        await store.PutAsync(latchKey, payload, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);
    }

    private async Task FlushPendingResetAsync(string latchKey, CancellationToken ct)
    {
        if (_pendingResets.TryRemove(latchKey, out _))
        {
            await DeleteUnknownLatchAsync(latchKey, ct).ConfigureAwait(false);
        }
    }

    private async Task DeleteUnknownLatchAsync(string latchKey, CancellationToken ct)
    {
        INatsKVStore store = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        try
        {
            await store.DeleteAsync(latchKey, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (NatsKVKeyNotFoundException)
        {
        }
    }

    private async Task ClearUnknownLatchBestEffortAsync(string latchKey, DateTimeOffset resetAtUtc)
    {
        try
        {
            INatsKVStore store = await GetMetaStoreAsync(CancellationToken.None).ConfigureAwait(false);
            NatsResult<NatsKVEntry<byte[]>> entry = await store
                .TryGetEntryAsync<byte[]>(latchKey, revision: 0, NatsRawSerializer<byte[]>.Default, CancellationToken.None)
                .ConfigureAwait(false);
            if (!entry.Success
                || entry.Value.Operation != NatsKVOperation.Put
                || entry.Value.Value is not { Length: > 0 } bytes)
            {
                return;
            }

            NatsOAuthUnknownLatchRecord record = _serializer.Deserialize<NatsOAuthUnknownLatchRecord>(bytes);
            if (record.LatchedAtUtc <= resetAtUtc)
            {
                await store.DeleteAsync(latchKey, new NatsKVDeleteOpts { Revision = entry.Value.Revision }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Best-effort async cleanup; FlushPendingResetAsync ensures durability on the next local refresh.
        }
    }

    private async Task ReleaseLockQuietlyAsync(string lockKey, ulong lockRevision)
    {
        try
        {
            _ = await _leaseManager.ReleaseAsync(lockKey, lockRevision, purge: false, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Lock may already have expired or connection closed; TTL prevents permanent deadlock.
        }
    }

    private async Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);

    private static OAuthRefreshResult CreateUnknownResult(string reason) =>
        new(
            OAuthRefreshStatus.OutcomeUnknown,
            Material: null,
            ErrorMessage: $"{reason} Call ResetUnknownOutcome before retrying.");

    private static bool HasVersionAdvanced(string? entryVersion, AccountAuthMaterial? current) =>
        current?.VersionTag is not null
        && !string.Equals(entryVersion, current.VersionTag, StringComparison.Ordinal);
}
