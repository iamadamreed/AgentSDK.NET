namespace AgentSdk.BehaviorTree;

/// <summary>
/// Result returned by <see cref="BehaviorTreeDiffer.Diff"/>.
/// </summary>
/// <param name="HasChanges">True when at least one structural difference was detected.</param>
/// <param name="Summary">Short one-line summary of added/removed/changed counts.</param>
/// <param name="Entries">Deterministic ordered list of diff entries.</param>
public sealed record BehaviorDiffReport(bool HasChanges, string Summary, IReadOnlyList<BehaviorDiffEntry> Entries);
