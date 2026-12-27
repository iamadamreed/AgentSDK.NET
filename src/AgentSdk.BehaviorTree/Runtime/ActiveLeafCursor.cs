namespace AgentSdk.BehaviorTree;

/// <summary>
/// Cursor describing a single active or parked leaf node inside a running Behavior Tree.
/// </summary>
/// <param name="LeafId">Stable display/target identifier of the leaf.</param>
/// <param name="ScopePath">Canonical structural path within the compiled tree.</param>
/// <param name="IsAgentLeaf">True when this cursor represents an <see cref="AgentNode"/>.</param>
/// <param name="MutatesWorkspace">True when this leaf may modify workspace files.</param>
public readonly record struct ActiveLeafCursor(
    string LeafId,
    string ScopePath,
    bool IsAgentLeaf = false,
    bool MutatesWorkspace = false);
