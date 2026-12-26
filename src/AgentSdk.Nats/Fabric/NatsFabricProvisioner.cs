using System.Collections.Concurrent;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using NATS.Client.ObjectStore;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Validates fail-closed specifications and provisions all JetStream streams, KV buckets,
/// and object-store buckets required by AgentSDK.NET.
/// </summary>
public sealed class NatsFabricProvisioner
{
    private const long DefaultFileStreamMaxBytes = 1024L * 1024L * 1024L;
    private const long DefaultMemoryStreamMaxBytes = FabricLimits.Unlimited;
    private const long DefaultFileSessionStreamMaxBytes = 128L * 1024L * 1024L;
    private const long DefaultMemorySessionStreamMaxBytes = FabricLimits.Unlimited;
    private const int DefaultMaxMsgSize = 8 * 1024 * 1024;
    private const long DefaultFileKvMaxBytes = 256L * 1024L * 1024L;
    private const long DefaultMemoryKvMaxBytes = FabricLimits.Unlimited;
    private const int DefaultKvMaxValueSize = 4 * 1024 * 1024;
    private const long DefaultFileArtifactStoreMaxBytes = 2L * 1024L * 1024L * 1024L;
    private const long DefaultMemoryArtifactStoreMaxBytes = FabricLimits.Unlimited;

    private long EffectiveStreamMaxBytes => _options.Storage == StreamStorage.Memory ? DefaultMemoryStreamMaxBytes : DefaultFileStreamMaxBytes;
    private long EffectiveSessionStreamMaxBytes => _options.Storage == StreamStorage.Memory ? DefaultMemorySessionStreamMaxBytes : DefaultFileSessionStreamMaxBytes;
    private long EffectiveKvMaxBytes => _options.Storage == StreamStorage.Memory ? DefaultMemoryKvMaxBytes : DefaultFileKvMaxBytes;
    private long EffectiveArtifactStoreMaxBytes => _options.Storage == StreamStorage.Memory ? DefaultMemoryArtifactStoreMaxBytes : DefaultFileArtifactStoreMaxBytes;

    private readonly NatsFabricOptions _options;
    private readonly SubjectRegistry _subjects;
    private readonly ConcurrentDictionary<string, Task<INatsKVStore>> _kvStores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<INatsObjStore>> _objectStores = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of <see cref="NatsFabricProvisioner"/>.
    /// </summary>
    /// <param name="connection">The active NATS connection.</param>
    /// <param name="options">Fabric configuration options.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    public NatsFabricProvisioner(
        INatsConnection connection,
        NatsFabricOptions options,
        SubjectRegistry subjects)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(subjects);

        _options = options;
        _subjects = subjects;
        JetStream = CreateJetStreamContext(connection, options);
        KeyValue = new NatsKVContext(JetStream);
        ObjectStore = new NatsObjContext(JetStream);
    }

    /// <summary>
    /// Gets the effective Object Store bucket name, scoped with <see cref="NatsFabricOptions.LeafNodeId"/>
    /// when configured so hub and leaf nodes never share identical Object Store names.
    /// </summary>
    public string EffectiveArtifactsBucket =>
        string.IsNullOrWhiteSpace(_options.LeafNodeId)
            ? _subjects.ArtifactsBucket
            : $"{_subjects.ArtifactsBucket}_{SubjectRegistry.SanitizeToken(_options.LeafNodeId.Trim())}";

    /// <summary>Gets the JetStream context bound to the connection.</summary>
    public INatsJSContext JetStream { get; }

    /// <summary>Gets the JetStream Key-Value context bound to the connection.</summary>
    public INatsKVContext KeyValue { get; }

    /// <summary>Gets the JetStream Object Store context bound to the connection.</summary>
    public INatsObjContext ObjectStore { get; }

    /// <summary>Builds the fail-closed spec for the consolidated <c>&lt;P&gt;_EVENTS</c> stream.</summary>
    public StreamSpec BuildEventsStreamSpec() => new()
    {
        Name = _subjects.EventsStream,
        Subjects = [_subjects.EventsAllWildcard()],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.Old,
        MaxAge = TimeSpan.FromDays(30),
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
        MaxConsumers = _options.DefaultMaxConsumers,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_INBOX</c> agent-to-agent inbox stream.</summary>
    public StreamSpec BuildInboxStreamSpec() => new()
    {
        Name = _subjects.InboxStream,
        Subjects = [_subjects.InboxAllWildcard()],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.New,
        MaxAge = TimeSpan.FromDays(7),
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
        MaxConsumers = _options.DefaultMaxConsumers,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_GATES</c> durable human-gate stream.</summary>
    public StreamSpec BuildGatesStreamSpec() => new()
    {
        Name = _subjects.GatesStream,
        Subjects = [_subjects.GatesAllWildcard()],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.Old,
        MaxAge = TimeSpan.FromDays(30),
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
        MaxMsgsPerSubject = 1,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_SCHEDULES</c> scheduled-message stream.</summary>
    public StreamSpec BuildSchedulesStreamSpec() => new()
    {
        Name = _subjects.SchedulesStream,
        Subjects = [_subjects.SchedulesAllWildcard()],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.Old,
        MaxAge = TimeSpan.FromDays(90),
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
        AllowMsgSchedules = true,
        AllowMsgTtl = true,
    };

    /// <summary>Builds the fail-closed spec for the immutable <c>&lt;P&gt;_CAP_VERSIONS</c> (<c>pbver</c>) stream.</summary>
    public StreamSpec BuildCapVersionsStreamSpec() => new()
    {
        Name = _subjects.CapVersionsStream,
        Subjects = [_subjects.CapVersionsAllWildcard()],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.New,
        MaxAge = FabricLimits.UnlimitedDuration,
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
        MaxMsgsPerSubject = 1,
        DiscardNewPerSubject = true,
        DenyDelete = true,
        DenyPurge = true,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_FX</c> work-queue stream.</summary>
    public StreamSpec BuildWorkQueueStreamSpec() => new()
    {
        Name = _subjects.WorkQueueStream,
        Subjects = [_subjects.WorkQueueAllWildcard()],
        Storage = _options.Storage,
        Retention = StreamRetention.WorkQueue,
        Discard = StreamDiscard.New,
        MaxAge = FabricLimits.UnlimitedDuration,
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_SENDS</c> inbox stream.</summary>
    public StreamSpec BuildSendsStreamSpec() => new()
    {
        Name = _subjects.SendsStream,
        Subjects = [$"{_subjects.SubjectPrefix}.sends.>"],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.Old,
        MaxAge = TimeSpan.FromDays(7),
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_RUN_IN</c> run-input stream.</summary>
    public StreamSpec BuildRunInputStreamSpec() => new()
    {
        Name = _subjects.RunInputStream,
        Subjects = [$"{_subjects.SubjectPrefix}.run.in.>"],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.Old,
        MaxAge = TimeSpan.FromDays(30),
        MaxBytes = EffectiveStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
    };

    /// <summary>Builds the fail-closed spec for a per-session durable event journal stream.</summary>
    /// <param name="sessionId">Target session identifier.</param>
    public StreamSpec BuildSessionEventStreamSpec(SessionId sessionId) => new()
    {
        Name = _subjects.SessionEventStream(sessionId),
        Subjects = [_subjects.SessionEventSubject(sessionId)],
        Storage = _options.Storage,
        Retention = StreamRetention.Limits,
        Discard = StreamDiscard.Old,
        MaxAge = TimeSpan.FromDays(30),
        MaxBytes = EffectiveSessionStreamMaxBytes,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = DefaultMaxMsgSize,
        DuplicatesWindow = _options.DuplicatesWindow,
        Replicas = _options.Replicas,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_SESSIONS</c> KV bucket.</summary>
    public KvBucketSpec BuildSessionsBucketSpec() => BuildKvSpec(_subjects.SessionsBucket, history: 5, ttl: FabricLimits.UnlimitedDuration);

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_WORKERS</c> KV bucket.</summary>
    public KvBucketSpec BuildWorkersBucketSpec() => BuildKvSpec(_subjects.WorkersBucket, history: 1, ttl: _options.WorkerHeartbeatTtl) with
    {
        LimitMarkerTtl = _options.WorkersLimitMarkerTtl,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_LEASES</c> KV bucket.</summary>
    public KvBucketSpec BuildLeasesBucketSpec() => BuildKvSpec(_subjects.LeasesBucket, history: 1, ttl: _options.AccountLeaseTtl) with
    {
        LimitMarkerTtl = _options.AccountLeaseTtl,
    };

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_CAPABILITIES</c> KV bucket.</summary>
    public KvBucketSpec BuildCapabilitiesBucketSpec() => BuildKvSpec(_subjects.CapabilitiesBucket, history: 10, ttl: FabricLimits.UnlimitedDuration);

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_META</c> KV bucket.</summary>
    public KvBucketSpec BuildMetaBucketSpec() => BuildKvSpec(_subjects.MetaBucket, history: 5, ttl: FabricLimits.UnlimitedDuration);

    /// <summary>Builds the fail-closed spec for the <c>&lt;P&gt;_ARTIFACTS</c> object store bucket.</summary>
    public ObjectStoreBucketSpec BuildArtifactsBucketSpec() => new()
    {
        Bucket = EffectiveArtifactsBucket,
        MaxBytes = EffectiveArtifactStoreMaxBytes,
        Ttl = FabricLimits.UnlimitedDuration,
        Storage = _options.Storage,
        Replicas = _options.Replicas,
    };

    /// <summary>
    /// Validates all fabric specifications fail-closed and creates or updates all core streams,
    /// KV buckets, and object-store buckets.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task ProvisionAsync(CancellationToken ct = default)
    {
        StreamSpec[] streams =
        [
            BuildEventsStreamSpec(),
            BuildInboxStreamSpec(),
            BuildGatesStreamSpec(),
            BuildSendsStreamSpec(),
            BuildWorkQueueStreamSpec(),
            BuildRunInputStreamSpec(),
        ];
        KvBucketSpec[] buckets =
        [
            BuildSessionsBucketSpec(),
            BuildWorkersBucketSpec(),
            BuildCapabilitiesBucketSpec(),
            BuildMetaBucketSpec(),
            BuildLeasesBucketSpec(),
        ];
        ObjectStoreBucketSpec artifacts = BuildArtifactsBucketSpec();

        // Validate every spec up front before touching the NATS server.
        foreach (StreamSpec spec in streams)
        {
            spec.Validate();
        }

        foreach (KvBucketSpec spec in buckets)
        {
            spec.Validate();
        }

        artifacts.Validate();

        try
        {
            foreach (StreamSpec spec in streams)
            {
                await JetStream.CreateOrUpdateStreamAsync(spec.ToStreamConfig(), ct).ConfigureAwait(false);
            }

            foreach (KvBucketSpec spec in buckets)
            {
                await KeyValue.CreateOrUpdateStoreAsync(spec.ToKvConfig(), ct).ConfigureAwait(false);
            }

            await EnsureObjectStoreAsync(artifacts, ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException($"Failed to provision NATS fabric: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Ensures the consolidated <c>&lt;P&gt;_EVENTS</c> durable event journal stream exists.
    /// </summary>
    /// <param name="sessionId">Target session identifier (preserved for compatibility).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task EnsureSessionEventStreamAsync(SessionId sessionId, CancellationToken ct = default)
    {
        _ = sessionId;
        StreamSpec spec = BuildEventsStreamSpec();
        try
        {
            await JetStream.CreateOrUpdateStreamAsync(spec.ToStreamConfig(), ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"Failed to ensure consolidated event stream '{spec.Name}': {ex.Message}",
                ex);
        }
    }

    /// <summary>Opens an existing JetStream KV bucket by name.</summary>
    /// <param name="bucket">The bucket name.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<INatsKVStore> GetKvStoreAsync(string bucket, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        return GetOrCacheAsync(
            _kvStores,
            bucket,
            name => KeyValue.GetStoreAsync(name, ct).AsTask(),
            ct);
    }

    /// <summary>Opens an existing JetStream Object Store bucket by name.</summary>
    /// <param name="bucket">The bucket name.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<INatsObjStore> GetObjectStoreAsync(string bucket, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        string resolvedBucket = string.Equals(bucket, _subjects.ArtifactsBucket, StringComparison.Ordinal)
            ? EffectiveArtifactsBucket
            : bucket;
        return GetOrCacheAsync(
            _objectStores,
            resolvedBucket,
            name => ObjectStore.GetObjectStoreAsync(name, ct).AsTask(),
            ct);
    }

    private static async Task<TStore> GetOrCacheAsync<TStore>(
        ConcurrentDictionary<string, Task<TStore>> cache,
        string bucket,
        Func<string, Task<TStore>> factory,
        CancellationToken ct)
    {
        Task<TStore> task = cache.GetOrAdd(bucket, factory);
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (task.IsFaulted || task.IsCanceled)
            {
                cache.TryRemove(new KeyValuePair<string, Task<TStore>>(bucket, task));
            }

            throw;
        }
    }

    private static NatsJSContext CreateJetStreamContext(INatsConnection connection, NatsFabricOptions options)
    {
        string? domain = string.IsNullOrWhiteSpace(options.JetStreamDomain) ? null : options.JetStreamDomain.Trim();
        string? apiPrefix = string.IsNullOrWhiteSpace(options.JsApiPrefix) ? null : options.JsApiPrefix.Trim();

        if (domain is not null && apiPrefix is not null)
        {
            throw new InvalidOperationException(
                "NatsFabricOptions.JetStreamDomain and NatsFabricOptions.JsApiPrefix cannot both be specified.");
        }

        if (domain is null && apiPrefix is null)
        {
            return new NatsJSContext(connection);
        }

        NatsJSOpts jsOpts = new(connection.Opts, apiPrefix: apiPrefix, domain: domain);
        return new NatsJSContext(connection, jsOpts);
    }

    private async Task EnsureObjectStoreAsync(ObjectStoreBucketSpec spec, CancellationToken ct)
    {
        try
        {
            await ObjectStore.GetObjectStoreAsync(spec.Bucket, ct).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 404)
        {
            await ObjectStore.CreateObjectStoreAsync(spec.ToObjConfig(), ct).ConfigureAwait(false);
        }
    }

    private KvBucketSpec BuildKvSpec(string bucket, int history, TimeSpan ttl) => new()
    {
        Bucket = bucket,
        History = history,
        MaxValueSize = DefaultKvMaxValueSize,
        MaxBytes = EffectiveKvMaxBytes,
        Ttl = ttl,
        Storage = _options.Storage,
        Replicas = _options.Replicas,
    };
}
