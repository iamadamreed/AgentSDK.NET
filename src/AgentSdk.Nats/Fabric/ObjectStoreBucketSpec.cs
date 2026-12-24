using NATS.Client.ObjectStore;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Fail-closed JetStream Object Store bucket specification requiring explicit limits and replicas.
/// </summary>
public sealed record ObjectStoreBucketSpec
{
    /// <summary>Gets the object store bucket name.</summary>
    public required string Bucket { get; init; }

    /// <summary>Gets the explicit maximum bucket byte size (<c>&gt; 0</c> or <see cref="FabricLimits.Unlimited"/>).</summary>
    public required long MaxBytes { get; init; }

    /// <summary>Gets the explicit object TTL (<c>&gt; 0</c> or <c>TimeSpan.FromTicks(-1)</c> for unlimited).</summary>
    public required TimeSpan Ttl { get; init; }

    /// <summary>Gets the backing storage tier.</summary>
    public required StreamStorage Storage { get; init; }

    /// <summary>Gets the explicit replica count (<c>1</c> or <c>&gt;= 3</c>).</summary>
    public required int Replicas { get; init; }

    /// <summary>
    /// Validates every field of this object store bucket specification, throwing immediately on invalid values.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Bucket))
        {
            throw new InvalidOperationException("ObjectStoreBucketSpec.Bucket must not be null or whitespace.");
        }

        StreamSpec.ValidateLimit(MaxBytes, nameof(MaxBytes));
        StreamSpec.ValidateDuration(Ttl, nameof(Ttl));
        StreamSpec.ValidateReplicas(Replicas);
    }

    /// <summary>
    /// Validates and translates this specification into a <see cref="NatsObjConfig"/>.
    /// </summary>
    /// <returns>The validated JetStream object store configuration.</returns>
    public NatsObjConfig ToObjConfig()
    {
        Validate();
        return new NatsObjConfig(Bucket)
        {
            MaxBytes = MaxBytes,
            MaxAge = Ttl == FabricLimits.UnlimitedDuration ? TimeSpan.Zero : Ttl,
            Storage = Storage == StreamStorage.Memory ? NatsObjStorageType.Memory : NatsObjStorageType.File,
            NumberOfReplicas = Replicas,
        };
    }
}
