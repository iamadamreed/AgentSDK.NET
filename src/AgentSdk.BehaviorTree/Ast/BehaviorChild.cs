#if !NETSTANDARD2_0
using System.Text.Json.Serialization;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Value-union representing either a reference to a named node or an inline <see cref="BehaviorNode"/>.
/// Serializes as a bare JSON string for references and as an object for inline nodes.
/// </summary>
/// <param name="RefName">Referenced node name when non-null.</param>
/// <param name="InlineNode">Inline node definition when non-null.</param>
#if !NETSTANDARD2_0
[JsonConverter(typeof(BehaviorChildJsonConverter))]
#endif
public readonly record struct BehaviorChild(string? RefName, BehaviorNode? InlineNode)
{
    /// <summary>Creates a reference child pointing to <paramref name="name"/>.</summary>
    public static BehaviorChild FromRef(string name) => new(name, null);

    /// <summary>Creates an inline child node.</summary>
    public static BehaviorChild FromNode(BehaviorNode node) => new(null, node);

    /// <summary>True when this child references a named node in <see cref="BehaviorTreeDefinition.Nodes"/>.</summary>
    public bool IsRef => RefName is not null;

    /// <summary>Implicitly wraps a string node name as a reference child.</summary>
    public static implicit operator BehaviorChild(string name) => new(name, null);

    /// <summary>Implicitly wraps a <see cref="NodeRef"/> as a reference child.</summary>
    public static implicit operator BehaviorChild(NodeRef nodeRef) => new(nodeRef.Name, null);

    /// <summary>Implicitly wraps a <see cref="BehaviorNode"/> as an inline child.</summary>
    public static implicit operator BehaviorChild(BehaviorNode node) => new(null, node);
}
