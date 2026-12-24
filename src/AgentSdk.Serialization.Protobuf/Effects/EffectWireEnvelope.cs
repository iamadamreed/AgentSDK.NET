using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire envelope carrying routing metadata and a typed effect payload.
/// </summary>
public sealed record EffectWireEnvelope
{
    /// <summary>Gets the unique identifier of this effect instance.</summary>
    public required string EffectId { get; init; }

    /// <summary>Gets the idempotency key used for deduplication.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Gets the root workflow run identifier.</summary>
    public required RunId RootRunId { get; init; }

    /// <summary>Gets the numeric priority lane for scheduling.</summary>
    public int PriorityLane { get; init; }

    /// <summary>Gets the numeric routing mode selector.</summary>
    public int RoutingMode { get; init; }

    /// <summary>Gets the optional preferred worker identifier.</summary>
    public WorkerId? PreferredWorkerId { get; init; }

    /// <summary>Gets the optional preferred account slot identifier.</summary>
    public AccountId? PreferredAccountId { get; init; }

    /// <summary>Gets the optional required agent provider identifier.</summary>
    public AgentProviderId? RequiredProvider { get; init; }

    /// <summary>Gets ordered fallback provider identifiers.</summary>
    public IReadOnlyList<AgentProviderId> FallbackProviders { get; init; } = [];

    /// <summary>Gets placement tags constraining worker selection.</summary>
    public IReadOnlyList<string> PlacementTags { get; init; } = [];

    /// <summary>Gets host capabilities required to execute this effect.</summary>
    public IReadOnlyList<string> RequiredHostCapabilities { get; init; } = [];

    /// <summary>Gets the maximum number of delivery attempts.</summary>
    public int MaxDeliver { get; init; } = 3;

    /// <summary>Gets the acknowledgement wait timeout in milliseconds.</summary>
    public long AckWaitMs { get; init; } = 30_000;

    /// <summary>Gets the optional UTC timestamp until which provider caches remain warm.</summary>
    public DateTimeOffset? CacheWarmUntilUtc { get; init; }

    /// <summary>Gets the discriminator indicating which effect payload property is populated.</summary>
    public EffectWireKind Kind { get; init; }

    /// <summary>Gets the payload when <see cref="Kind"/> is <see cref="EffectWireKind.SpawnAgent"/>.</summary>
    public SpawnAgentWireEffect? SpawnAgent { get; init; }

    /// <summary>Gets the payload when <see cref="Kind"/> is <see cref="EffectWireKind.EvaluateGate"/>.</summary>
    public EvaluateGateWireEffect? EvaluateGate { get; init; }

    /// <summary>Gets the payload when <see cref="Kind"/> is <see cref="EffectWireKind.ParkForHuman"/>.</summary>
    public ParkForHumanWireEffect? ParkForHuman { get; init; }

    /// <summary>Gets the payload when <see cref="Kind"/> is <see cref="EffectWireKind.Escalate"/>.</summary>
    public EscalateWireEffect? Escalate { get; init; }

    /// <summary>Gets the payload when <see cref="Kind"/> is <see cref="EffectWireKind.CompleteRun"/>.</summary>
    public CompleteRunWireEffect? CompleteRun { get; init; }

    /// <summary>Gets the payload when <see cref="Kind"/> is <see cref="EffectWireKind.CustomWork"/>.</summary>
    public CustomWorkWireEffect? CustomWork { get; init; }
}
