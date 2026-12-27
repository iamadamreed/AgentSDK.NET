namespace AgentSdk.BehaviorTree;

/// <summary>Scope of a declared budget counter.</summary>
public enum CountScope
{
    /// <summary>Counter resets whenever its declaring node is re-entered after exiting.</summary>
    Node = 1,

    /// <summary>Counter persists for the entire lifetime of the run.</summary>
    Run = 2,
}
