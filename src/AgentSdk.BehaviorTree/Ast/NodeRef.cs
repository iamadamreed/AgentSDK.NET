namespace AgentSdk.BehaviorTree;

/// <summary>Zero-allocation reference to a named Behavior Tree node.</summary>
/// <param name="Name">Name of the node inside <see cref="BehaviorTreeDefinition.Nodes"/>.</param>
public readonly record struct NodeRef(string Name)
{
    /// <summary>Implicitly converts a string node name to a <see cref="NodeRef"/>.</summary>
    public static implicit operator NodeRef(string name) => new(name);

    /// <inheritdoc />
    public override string ToString() => Name ?? string.Empty;
}
