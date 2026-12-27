namespace AgentSdk.BehaviorTree;

/// <summary>
/// Instantiates a shared named subtree from <see cref="BehaviorTreeDefinition.Nodes"/>,
/// preserving caller provenance in trace addresses (<c>Target/i @ Caller</c>).
/// </summary>
public sealed record UseNode : BehaviorNode
{
    /// <summary>Gets the target named node identifier.</summary>
    public required string Target { get; init; }
}
