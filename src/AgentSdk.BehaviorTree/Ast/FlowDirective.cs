using System.Diagnostics.CodeAnalysis;

namespace AgentSdk.BehaviorTree;

/// <summary>Built-in control-flow directives returned by leaves or directed transitions.</summary>
[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Standard Behavior Tree directive vocabulary.")]
public enum FlowDirective
{
    /// <summary>Resolves the current node as succeeded.</summary>
    Succeed = 1,

    /// <summary>Resolves the current node as failed.</summary>
    Fail = 2,

    /// <summary>Re-enters the current enclosing node cleanly.</summary>
    Retry = 3,

    /// <summary>Hibernates the active leaf cursor(s) at <c>0 MB</c> RAM.</summary>
    Park = 4,

    /// <summary>Restores hibernated leaf cursor(s) captured on park.</summary>
    Resume = 5,

    /// <summary>Completes the entire run successfully.</summary>
    Complete = 6,

    /// <summary>Escalates the entire run to a human operator.</summary>
    Escalate = 7,

    /// <summary>Aborts the entire run immediately.</summary>
    Abort = 8,
}
