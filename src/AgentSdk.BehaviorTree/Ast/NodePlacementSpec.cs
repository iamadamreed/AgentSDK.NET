#if !NETSTANDARD2_0
using AgentSdk.Abstractions.Identifiers;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Optional distributed scheduling and affinity constraints attached to an <see cref="AgentNode"/>
/// or <see cref="GateNode"/> leaf and propagated on its entry effect.
/// </summary>
public sealed record NodePlacementSpec
{
#if !NETSTANDARD2_0
    /// <summary>Gets an optional target worker identifier to route this node onto.</summary>
    public WorkerId? TargetWorkerId { get; init; }
#else
    /// <summary>Gets an optional target worker identifier to route this node onto.</summary>
    public string? TargetWorkerId { get; init; }
#endif

    /// <summary>
    /// Gets a value indicating whether routing must fail/reject rather than fall back when
    /// <see cref="TargetWorkerId"/> is unavailable.
    /// </summary>
    public bool StrictTarget { get; init; }

    /// <summary>Gets optional placement tags that matching workers must satisfy.</summary>
    public IReadOnlyList<string> PlacementTags { get; init; } = [];

    /// <summary>Gets optional host capability names required on the executing worker.</summary>
    public IReadOnlyList<string> RequiredHostCapabilities { get; init; } = [];
}
