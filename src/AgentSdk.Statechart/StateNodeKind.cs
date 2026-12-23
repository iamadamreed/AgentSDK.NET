namespace AgentSdk.Statechart;

/// <summary>
/// Specifies the structural kind of a node within a statechart definition.
/// </summary>
public enum StateNodeKind
{
    /// <summary>
    /// A leaf state with no child states.
    /// </summary>
    Atomic = 0,

    /// <summary>
    /// A composite state that contains child states with one active child at a time.
    /// </summary>
    Compound = 1,

    /// <summary>
    /// A composite state whose child regions execute concurrently.
    /// </summary>
    Parallel = 2,

    /// <summary>
    /// A terminal state indicating completion of its containing region or machine.
    /// </summary>
    Final = 3,

    /// <summary>
    /// A pseudo-state that restores the most recently active direct child of its parent.
    /// </summary>
    ShallowHistory = 4,

    /// <summary>
    /// A pseudo-state that restores the exact nested active leaf configuration of its parent.
    /// </summary>
    DeepHistory = 5,
}
