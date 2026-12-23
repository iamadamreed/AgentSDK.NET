namespace AgentSdk.Abstractions.Events;

/// <summary>
/// High-level lifecycle states tracked by <c>SessionFold</c> and <c>SessionRuntime</c>.
/// </summary>
public enum SessionState
{
    /// <summary>Initial unspecified state.</summary>
    Unspecified = 0,
    /// <summary>Launching or resuming the harness process.</summary>
    Starting = 1,
    /// <summary>Process is warm and ready for instant turn execution.</summary>
    WarmIdle = 2,
    /// <summary>Actively executing a prompt turn.</summary>
    RunningTurn = 3,
    /// <summary>Waiting for an external human or subagent resolution before hibernating.</summary>
    WaitingExternal = 4,
    /// <summary>Process exited cleanly (0 MB RAM); ready to resume from durable checkpoint.</summary>
    AsleepIdle = 5,
    /// <summary>Session is permanently closed.</summary>
    Closed = 6,
}
