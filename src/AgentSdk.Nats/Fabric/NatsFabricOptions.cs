using NATS.Client.Core;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Configuration options controlling the NATS JetStream, KV, and Object Store distributed fabric.
/// </summary>
public sealed class NatsFabricOptions
{
    /// <summary>Gets or sets the NATS server URL.</summary>
    public string Url { get; set; } = "nats://127.0.0.1:4222";

    /// <summary>Gets or sets the root subject prefix (default <c>"ag"</c>).</summary>
    public string SubjectPrefix { get; set; } = "ag";

    /// <summary>
    /// Gets or sets an optional stream and bucket prefix override; defaults to uppercase <see cref="SubjectPrefix"/>.
    /// </summary>
    public string? StreamPrefix { get; set; }

    /// <summary>Gets the effective uppercase stream and bucket name prefix.</summary>
    public string EffectiveStreamPrefix =>
        string.IsNullOrWhiteSpace(StreamPrefix)
            ? SubjectPrefix.ToUpperInvariant()
            : StreamPrefix;

    /// <summary>Gets or sets the logical environment profile token (for example <c>"default"</c>, <c>"prod"</c>).</summary>
    public string Profile { get; set; } = "default";

    /// <summary>Gets or sets the default backing storage tier for provisioned streams and buckets.</summary>
    public StreamStorage Storage { get; set; } = StreamStorage.File;

    /// <summary>Gets or sets the explicit replication factor (<c>1</c> or <c>&gt;= 3</c>).</summary>
    public int Replicas { get; set; } = 1;

    /// <summary>Gets or sets the worker heartbeat TTL advertised in <c>&lt;P&gt;_WORKERS</c>.</summary>
    public TimeSpan WorkerHeartbeatTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the default maximum consumer count configured on shared multi-tenant streams.</summary>
    public int DefaultMaxConsumers { get; set; } = 1024;

    /// <summary>Gets or sets the default lease TTL configured on <c>&lt;P&gt;_LEASES</c>.</summary>
    public TimeSpan AccountLeaseTtl { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets the TTL limit marker duration configured on <c>&lt;P&gt;_WORKERS</c> for dead-worker takeover.</summary>
    public TimeSpan WorkersLimitMarkerTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets the default JetStream consumer acknowledgement lease duration.</summary>
    public TimeSpan DefaultAckWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the heartbeat interval used to extend active work-queue leases via <c>AckProgress</c>.</summary>
    public TimeSpan AckProgressInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the explicit deduplication window configured on every JetStream stream.</summary>
    public TimeSpan DuplicatesWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets a value indicating whether DI registers <c>NatsAgentClient</c> as the default <c>IAgentClient</c>.</summary>
    public bool UseNatsAgentClient { get; set; }

    /// <summary>
    /// Gets or sets an optional JetStream domain used for multi-region or hub/leaf routing.
    /// Mutually exclusive with <see cref="JsApiPrefix"/>.
    /// </summary>
    public string? JetStreamDomain { get; set; }

    /// <summary>
    /// Gets or sets an optional custom JetStream API prefix (for example <c>"$JS.hub.API"</c>).
    /// Mutually exclusive with <see cref="JetStreamDomain"/>.
    /// </summary>
    public string? JsApiPrefix { get; set; }

    /// <summary>
    /// Gets or sets an optional leaf-node identifier appended to Object Store bucket names so hub
    /// and leaf nodes never share identical bucket names.
    /// </summary>
    public string? LeafNodeId { get; set; }

    /// <summary>Gets or sets an optional callback transforming the immutable <see cref="NatsOpts"/> record prior to connecting.</summary>
    public Func<NatsOpts, NatsOpts>? ConfigureConnection { get; set; }
}
