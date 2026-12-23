namespace AgentSdk.WorkQueue;

/// <summary>
/// Priority scheduling lanes ensuring interactive work is never starved by background factory runs.
/// Lower numeric values represent higher priority.
/// </summary>
public enum WorkPriorityLane
{
    /// <summary>Live human interactions, interrupts, and human-gate resumes.</summary>
    P0Interactive = 0,

    /// <summary>In-flight child tasks, stage-gate retries, reviews, and warm-cache forked subagents.</summary>
    P1InFlightAndWarmForks = 1,

    /// <summary>Admission-controlled backlog factory tasks and scheduled sweeps.</summary>
    P2BatchFactory = 2,
}
