#if !NETSTANDARD2_0
using System.Text.Json.Serialization;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Base polymorphic record for all Behavior Tree composite, leaf, and rule nodes.
/// </summary>
#if !NETSTANDARD2_0
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SelectNode), "select")]
[JsonDerivedType(typeof(FallbackNode), "fallback")]
[JsonDerivedType(typeof(SequenceNode), "sequence")]
[JsonDerivedType(typeof(ParallelNode), "parallel")]
[JsonDerivedType(typeof(AgentNode), "agent")]
[JsonDerivedType(typeof(GateNode), "gate")]
[JsonDerivedType(typeof(AwaitNode), "await")]
[JsonDerivedType(typeof(RuleNode), "rule")]
[JsonDerivedType(typeof(UseNode), "use")]
[JsonDerivedType(typeof(DirectiveNode), "directive")]
#endif
public abstract record BehaviorNode
{
    /// <summary>Gets an optional stable author identifier used in trace addresses and structural diffs.</summary>
    public string? Id { get; init; }

    /// <summary>Gets optional documentation rationale included in the canonical <c>FlowHash</c>.</summary>
    public string? Doc { get; init; }

    /// <summary>Gets optional bounded counters declared on this subtree.</summary>
    public IReadOnlyDictionary<string, BehaviorCountSpec>? Counts { get; init; }
}
