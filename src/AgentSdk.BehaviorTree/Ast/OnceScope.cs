namespace AgentSdk.BehaviorTree;

/// <summary>Scope of a rule's once-only firing latch.</summary>
public enum OnceScope
{
    /// <summary>Rule may fire repeatedly.</summary>
    None = 0,

    /// <summary>Rule may fire at most once per visit to its enclosing node.</summary>
    Node = 1,

    /// <summary>Rule may fire at most once per run.</summary>
    Run = 2,
}
