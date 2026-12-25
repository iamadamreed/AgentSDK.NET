using NATS.Client.JetStream.Models;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Fail-closed JetStream stream specification requiring explicit bounds and duplicate-window settings.
/// </summary>
public sealed record StreamSpec
{
    /// <summary>Gets the JetStream stream name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the non-empty list of subjects captured by the stream.</summary>
    public required IReadOnlyList<string> Subjects { get; init; }

    /// <summary>Gets the backing storage tier.</summary>
    public required StreamStorage Storage { get; init; }

    /// <summary>Gets the retention policy.</summary>
    public required StreamRetention Retention { get; init; }

    /// <summary>Gets the overflow discard policy.</summary>
    public required StreamDiscard Discard { get; init; }

    /// <summary>Gets the explicit maximum message age (<c>&gt; 0</c> or <c>TimeSpan.FromTicks(-1)</c> for unlimited).</summary>
    public required TimeSpan MaxAge { get; init; }

    /// <summary>Gets the explicit maximum stream byte size (<c>&gt; 0</c> or <see cref="FabricLimits.Unlimited"/>).</summary>
    public required long MaxBytes { get; init; }

    /// <summary>Gets the explicit maximum message count (<c>&gt; 0</c> or <see cref="FabricLimits.Unlimited"/>).</summary>
    public required long MaxMsgs { get; init; }

    /// <summary>Gets the explicit maximum single-message byte size (<c>&gt; 0</c> or <c>-1</c>).</summary>
    public required int MaxMsgSize { get; init; }

    /// <summary>Gets the explicit deduplication window (must be strictly greater than <see cref="TimeSpan.Zero"/>).</summary>
    public required TimeSpan DuplicatesWindow { get; init; }

    /// <summary>Gets the explicit replica count (<c>1</c> or <c>&gt;= 3</c>; <c>&lt;= 0</c> and <c>2</c> are rejected).</summary>
    public required int Replicas { get; init; }

    /// <summary>Gets the maximum number of consumers allowed on the stream (<c>-1</c> for unlimited).</summary>
    public int MaxConsumers { get; init; } = -1;

    /// <summary>Gets the maximum messages retained per subject (<c>-1</c> for unlimited).</summary>
    public long MaxMsgsPerSubject { get; init; } = -1;

    /// <summary>Gets a value indicating whether JetStream scheduled message delivery is enabled.</summary>
    public bool AllowMsgSchedules { get; init; }

    /// <summary>Gets a value indicating whether per-message TTL headers (<c>Nats-TTL</c> / <c>Nats-Schedule-TTL</c>) are enabled.</summary>
    public bool AllowMsgTtl { get; init; }

    /// <summary>Gets a value indicating whether <c>DiscardNew</c> applies per subject.</summary>
    public bool DiscardNewPerSubject { get; init; }

    /// <summary>Gets a value indicating whether message deletion is denied on the stream.</summary>
    public bool DenyDelete { get; init; }

    /// <summary>Gets a value indicating whether stream/subject purge is denied on the stream.</summary>
    public bool DenyPurge { get; init; }

    /// <summary>
    /// Validates every field of this stream specification, throwing immediately on omitted or invalid values.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new InvalidOperationException("StreamSpec.Name must not be null or whitespace.");
        }

        if (Subjects is null || Subjects.Count == 0 || Subjects.Any(static s => string.IsNullOrWhiteSpace(s)))
        {
            throw new InvalidOperationException("StreamSpec.Subjects must contain at least one non-empty subject.");
        }

        ValidateDuration(MaxAge, nameof(MaxAge));
        ValidateLimit(MaxBytes, nameof(MaxBytes));
        ValidateLimit(MaxMsgs, nameof(MaxMsgs));
        if (MaxMsgSize is <= 0 and not -1)
        {
            throw new InvalidOperationException($"StreamSpec.MaxMsgSize must be > 0 or -1 (was {MaxMsgSize}).");
        }

        if (DuplicatesWindow <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"StreamSpec.DuplicatesWindow must be explicitly greater than TimeSpan.Zero (was {DuplicatesWindow}).");
        }

        ValidateReplicas(Replicas);
    }

    /// <summary>
    /// Validates and translates this specification into a JetStream <see cref="StreamConfig"/>.
    /// </summary>
    /// <returns>The validated JetStream stream configuration.</returns>
    public StreamConfig ToStreamConfig()
    {
        Validate();
        return new StreamConfig(Name, [.. Subjects])
        {
            Storage = Storage == StreamStorage.Memory ? StreamConfigStorage.Memory : StreamConfigStorage.File,
            Retention = Retention switch
            {
                StreamRetention.Interest => StreamConfigRetention.Interest,
                StreamRetention.WorkQueue => StreamConfigRetention.Workqueue,
                _ => StreamConfigRetention.Limits,
            },
            Discard = Discard == StreamDiscard.New ? StreamConfigDiscard.New : StreamConfigDiscard.Old,
            MaxAge = MaxAge == FabricLimits.UnlimitedDuration ? TimeSpan.Zero : MaxAge,
            MaxBytes = MaxBytes,
            MaxMsgs = MaxMsgs,
            MaxMsgSize = MaxMsgSize,
            DuplicateWindow = DuplicatesWindow,
            NumReplicas = Replicas,
            AllowDirect = true,
            MaxConsumers = MaxConsumers,
            MaxMsgsPerSubject = MaxMsgsPerSubject,
            AllowMsgSchedules = AllowMsgSchedules,
            AllowMsgTTL = AllowMsgTtl,
            DiscardNewPerSubject = DiscardNewPerSubject,
            DenyDelete = DenyDelete,
            DenyPurge = DenyPurge,
        };
    }

    internal static void ValidateDuration(TimeSpan value, string paramName)
    {
        if (value <= TimeSpan.Zero && value != FabricLimits.UnlimitedDuration)
        {
            throw new InvalidOperationException(
                $"{paramName} must be > TimeSpan.Zero or TimeSpan.FromTicks(-1) for unlimited (was {value}).");
        }
    }

    internal static void ValidateLimit(long value, string paramName)
    {
        if (value <= 0 && value != FabricLimits.Unlimited)
        {
            throw new InvalidOperationException(
                $"{paramName} must be > 0 or FabricLimits.Unlimited (-1) (was {value}).");
        }
    }

    internal static void ValidateReplicas(int replicas)
    {
        if (replicas != 1 && replicas < 3)
        {
            throw new InvalidOperationException(
                $"Replicas must be explicitly 1 or >= 3 (2 is rejected to prevent split-brain quorums; was {replicas}).");
        }
    }
}
