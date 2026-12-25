using System.Globalization;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Accounts;

/// <summary>
/// Manages distributed TTL leases and execution mutexes inside the <c>&lt;P&gt;_LEASES</c>
/// JetStream KV bucket using atomic create, revision-checked TTL renewal, and revision-checked release.
/// </summary>
public sealed class NatsLeaseManager
{
    private const int WrongLastSequenceErrCode = 10071;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _defaultTtl;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsLeaseManager"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning JetStream and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for lease records.</param>
    /// <param name="timeProvider">Optional time provider supplying UTC timestamps.</param>
    /// <param name="options">Optional fabric options providing the default lease TTL.</param>
    public NatsLeaseManager(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null,
        NatsFabricOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _defaultTtl = options?.AccountLeaseTtl ?? TimeSpan.FromMinutes(2);
    }

    /// <summary>Builds the sanitized lease key for a provider account slot.</summary>
    public static string AccountLeaseKey(AgentProviderId provider, AccountId accountId) =>
        string.Concat(
            "acct.",
            SubjectRegistry.SanitizeToken(provider.Value),
            ".",
            SubjectRegistry.SanitizeToken(accountId.Value));

    /// <summary>Builds the sanitized distributed OAuth refresh lock key for a provider account slot.</summary>
    public static string OAuthLockKey(AgentProviderId provider, AccountId accountId) =>
        string.Concat(
            "oauth.lock.",
            SubjectRegistry.SanitizeToken(provider.Value),
            ".",
            SubjectRegistry.SanitizeToken(accountId.Value));

    /// <summary>Builds the sanitized distributed Antigravity execution mutex key for <paramref name="scope"/>.</summary>
    public static string AntigravityExecutionMutexKey(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return string.Concat("oauth.exec.antigravity.", SubjectRegistry.SanitizeToken(scope));
    }

    /// <summary>
    /// Clamps a requested lease TTL to whole seconds with a minimum of one second so JetStream
    /// <c>Nats-TTL</c> headers never evaluate to zero or negative durations.
    /// </summary>
    public static TimeSpan ClampTtl(TimeSpan ttl) =>
        TimeSpan.FromSeconds(ClampTtlSeconds(ttl));

    /// <summary>
    /// Formats a requested lease TTL as a NATS <c>Nats-TTL</c> header value clamped to at least <c>"1s"</c>.
    /// </summary>
    public static string FormatTtlHeader(TimeSpan ttl) =>
        string.Create(CultureInfo.InvariantCulture, $"{ClampTtlSeconds(ttl)}s");

    /// <summary>
    /// Attempts to atomically acquire a lease at <paramref name="key"/> using KV <c>CreateAsync</c> with TTL.
    /// </summary>
    /// <param name="key">Target KV key inside <c>&lt;P&gt;_LEASES</c>.</param>
    /// <param name="ownerId">Identifier of the caller acquiring the lease.</param>
    /// <param name="ttl">Optional lease TTL; clamped to at least <c>1s</c>.</param>
    /// <param name="metadata">Optional non-secret metadata stored with the lease.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the lease was acquired, the persisted lease record, and its KV revision.</returns>
    public async Task<(bool Acquired, NatsAccountLeaseRecord? Lease, ulong Revision)> TryAcquireAsync(
        string key,
        string ownerId,
        TimeSpan? ttl = null,
        string? metadata = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);

        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        TimeSpan effectiveTtl = ClampTtl(ttl ?? _defaultTtl);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        NatsAccountLeaseRecord record = new(
            key,
            ownerId,
            Guid.NewGuid().ToString("N"),
            now,
            now + effectiveTtl,
            metadata);
        byte[] payload = _serializer.Serialize(record).ToArray();

        try
        {
            ulong revision = await store
                .CreateAsync(key, payload, effectiveTtl, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            return (true, record, revision);
        }
        catch (NatsKVCreateException)
        {
            return (false, null, 0);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            return (false, null, 0);
        }
    }

    /// <summary>
    /// Attempts to renew an existing lease at <paramref name="expectedRevision"/> while applying a clamped
    /// per-message <c>Nats-TTL</c> header via JetStream <c>TryPublishAsync</c>.
    /// </summary>
    /// <remarks>
    /// <c>INatsKVStore.UpdateAsync</c> does not expose a <see cref="TimeSpan"/> TTL overload in NATS.NET 3.4.1,
    /// so renewal publishes directly to <c>$KV.&lt;bucket&gt;.&lt;key&gt;</c> with
    /// <c>Nats-Expected-Last-Subject-Sequence</c> and <c>Nats-TTL</c>.
    /// </remarks>
    /// <param name="key">Target KV key inside <c>&lt;P&gt;_LEASES</c>.</param>
    /// <param name="expectedRevision">Expected current KV revision.</param>
    /// <param name="currentLease">Current lease record whose token and acquisition timestamp are preserved.</param>
    /// <param name="ttl">Optional renewed TTL; clamped to at least <c>1s</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the renewal succeeded and the new KV revision.</returns>
    public async Task<(bool Renewed, ulong Revision)> TryRenewAsync(
        string key,
        ulong expectedRevision,
        NatsAccountLeaseRecord currentLease,
        TimeSpan? ttl = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(currentLease);
        if (expectedRevision == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRevision), expectedRevision, "Expected revision must be greater than zero.");
        }

        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        TimeSpan effectiveTtl = ClampTtl(ttl ?? _defaultTtl);
        string ttlHeader = FormatTtlHeader(effectiveTtl);
        NatsAccountLeaseRecord renewed = currentLease with
        {
            ExpiresAtUtc = _timeProvider.GetUtcNow() + effectiveTtl,
        };
        byte[] payload = _serializer.Serialize(renewed).ToArray();

        string subject = string.Concat("$KV.", _subjects.LeasesBucket, ".", key);
        NatsJSPubOpts opts = new()
        {
            ExpectedLastSubjectSequence = expectedRevision,
        };
        NatsHeaders headers = new()
        {
            ["Nats-TTL"] = ttlHeader,
        };

        NatsResult<PubAckResponse> result = await store.JetStreamContext
            .TryPublishAsync(subject, payload, NatsRawSerializer<byte[]>.Default, opts, headers, ct)
            .ConfigureAwait(false);

        if (!result.Success || result.Value is not { } ack || ack.Error is not null || ack.Seq == 0)
        {
            return (false, 0);
        }

        return (true, ack.Seq);
    }

    /// <summary>
    /// Releases a lease only if its current KV revision matches <paramref name="expectedRevision"/>.
    /// </summary>
    /// <param name="key">Target KV key inside <c>&lt;P&gt;_LEASES</c>.</param>
    /// <param name="expectedRevision">Expected current KV revision.</param>
    /// <param name="purge">When <see langword="true"/>, purges the key; otherwise writes a delete tombstone.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the lease was released; <see langword="false"/> if absent or revision mismatched.</returns>
    public async Task<bool> ReleaseAsync(
        string key,
        ulong expectedRevision,
        bool purge = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (expectedRevision == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRevision), expectedRevision, "Expected revision must be greater than zero.");
        }

        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        NatsKVDeleteOpts opts = new()
        {
            Revision = expectedRevision,
            Purge = purge,
        };

        try
        {
            if (purge)
            {
                await store.PurgeAsync(key, opts, ct).ConfigureAwait(false);
            }
            else
            {
                await store.DeleteAsync(key, opts, ct).ConfigureAwait(false);
            }

            return true;
        }
        catch (NatsKVWrongLastRevisionException)
        {
            return false;
        }
        catch (NatsKVKeyNotFoundException)
        {
            return false;
        }
        catch (NatsKVKeyDeletedException)
        {
            return false;
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the current lease record and KV revision at <paramref name="key"/>, or <c>(null, 0)</c> if absent.
    /// </summary>
    public async Task<(NatsAccountLeaseRecord? Lease, ulong Revision)> GetLeaseAsync(
        string key,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        INatsKVStore store = await GetStoreAsync(ct).ConfigureAwait(false);
        NatsResult<NatsKVEntry<byte[]>> entry = await store
            .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return (null, 0);
        }

        return (_serializer.Deserialize<NatsAccountLeaseRecord>(bytes), entry.Value.Revision);
    }

    /// <summary>
    /// Attempts to acquire the distributed Antigravity execution mutex (<c>oauth.exec.antigravity.&lt;scope&gt;</c>).
    /// </summary>
    public Task<(bool Acquired, NatsAccountLeaseRecord? Lease, ulong Revision)> TryAcquireAntigravityExecutionMutexAsync(
        string scope,
        string ownerId,
        TimeSpan? ttl = null,
        string? metadata = null,
        CancellationToken ct = default) =>
        TryAcquireAsync(AntigravityExecutionMutexKey(scope), ownerId, ttl, metadata, ct);

    /// <summary>
    /// Attempts to renew the distributed Antigravity execution mutex at <paramref name="expectedRevision"/>.
    /// </summary>
    public Task<(bool Renewed, ulong Revision)> TryRenewAntigravityExecutionMutexAsync(
        string scope,
        ulong expectedRevision,
        NatsAccountLeaseRecord currentLease,
        TimeSpan? ttl = null,
        CancellationToken ct = default) =>
        TryRenewAsync(AntigravityExecutionMutexKey(scope), expectedRevision, currentLease, ttl, ct);

    /// <summary>
    /// Releases the distributed Antigravity execution mutex when the revision matches <paramref name="expectedRevision"/>.
    /// </summary>
    public Task<bool> ReleaseAntigravityExecutionMutexAsync(
        string scope,
        ulong expectedRevision,
        bool purge = false,
        CancellationToken ct = default) =>
        ReleaseAsync(AntigravityExecutionMutexKey(scope), expectedRevision, purge, ct);

    private async Task<INatsKVStore> GetStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.LeasesBucket, ct).ConfigureAwait(false);

    private static int ClampTtlSeconds(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            return 1;
        }

        double seconds = Math.Ceiling(ttl.TotalSeconds);
        return seconds >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)seconds);
    }
}
