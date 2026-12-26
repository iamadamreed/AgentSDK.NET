using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Fail-closed JetStream Key-Value bucket specification requiring explicit limits and replicas.
/// </summary>
public sealed record KvBucketSpec
{
    /// <summary>Gets the KV bucket name.</summary>
    public required string Bucket { get; init; }

    /// <summary>Gets the per-key revision history depth (<c>1..64</c>).</summary>
    public required int History { get; init; }

    /// <summary>Gets the explicit maximum value size in bytes (<c>&gt; 0</c> or <c>-1</c>).</summary>
    public required int MaxValueSize { get; init; }

    /// <summary>Gets the explicit maximum bucket byte size (<c>&gt; 0</c> or <see cref="FabricLimits.Unlimited"/>).</summary>
    public required long MaxBytes { get; init; }

    /// <summary>Gets the explicit entry TTL (<c>&gt; 0</c> or <c>TimeSpan.FromTicks(-1)</c> for unlimited).</summary>
    public required TimeSpan Ttl { get; init; }

    /// <summary>Gets the backing storage tier.</summary>
    public required StreamStorage Storage { get; init; }

    /// <summary>Gets the explicit replica count (<c>1</c> or <c>&gt;= 3</c>).</summary>
    public required int Replicas { get; init; }

    /// <summary>Gets the optional per-key TTL limit marker duration for delete/purge marker expiration.</summary>
    public TimeSpan LimitMarkerTtl { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// Validates every field of this KV bucket specification, throwing immediately on invalid values.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Bucket))
        {
            throw new InvalidOperationException("KvBucketSpec.Bucket must not be null or whitespace.");
        }

        if (History is < 1 or > 64)
        {
            throw new InvalidOperationException($"KvBucketSpec.History must be between 1 and 64 (was {History}).");
        }

        if (MaxValueSize is <= 0 and not -1)
        {
            throw new InvalidOperationException($"KvBucketSpec.MaxValueSize must be > 0 or -1 (was {MaxValueSize}).");
        }

        StreamSpec.ValidateLimit(MaxBytes, nameof(MaxBytes));
        StreamSpec.ValidateDuration(Ttl, nameof(Ttl));
        StreamSpec.ValidateReplicas(Replicas);
    }

    /// <summary>
    /// Validates and translates this specification into a <see cref="NatsKVConfig"/>.
    /// </summary>
    /// <returns>The validated JetStream KV configuration.</returns>
    public NatsKVConfig ToKvConfig()
    {
        Validate();
        return new NatsKVConfig(Bucket)
        {
            History = History,
            MaxValueSize = MaxValueSize,
            MaxBytes = MaxBytes,
            MaxAge = Ttl == FabricLimits.UnlimitedDuration ? TimeSpan.Zero : Ttl,
            Storage = Storage == StreamStorage.Memory ? NatsKVStorageType.Memory : NatsKVStorageType.File,
            NumberOfReplicas = Replicas,
            LimitMarkerTTL = LimitMarkerTtl > TimeSpan.Zero ? LimitMarkerTtl : TimeSpan.Zero,
        };
    }
}
