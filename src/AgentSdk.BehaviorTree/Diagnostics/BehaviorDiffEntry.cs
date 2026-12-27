namespace AgentSdk.BehaviorTree;

/// <summary>
/// Single structural difference entry produced by <see cref="BehaviorTreeDiffer"/>.
/// </summary>
/// <param name="Kind">Change kind (<c>"Added"</c>, <c>"Removed"</c>, or <c>"Changed"</c>).</param>
/// <param name="Address">Canonical node or metadata address.</param>
/// <param name="Detail">Human-readable description of the change.</param>
public sealed record BehaviorDiffEntry(string Kind, string Address, string Detail);
