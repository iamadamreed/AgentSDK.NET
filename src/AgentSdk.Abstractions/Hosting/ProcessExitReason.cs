namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Classifies why a supervised child process exited.
/// </summary>
public enum ProcessExitReason
{
    /// <summary>Exited cleanly with status code <c>0</c>.</summary>
    Normal = 0,
    /// <summary>Exited normally with a non-zero status code.</summary>
    NonZeroExit = 1,
    /// <summary>Terminated via an explicit signal.</summary>
    Signaled = 2,
    /// <summary>Terminated after exceeding a timeout.</summary>
    Timeout = 3,
    /// <summary>Terminated due to an unexpected crash.</summary>
    Crash = 4,
    /// <summary>Terminated by out-of-memory enforcement.</summary>
    Oom = 5,
    /// <summary>Terminated by the runtime watchdog due to inactivity or health checks.</summary>
    WatchdogKilled = 6,
    /// <summary>Terminated because its supervising lease expired.</summary>
    LeaseExpired = 7,
    /// <summary>Terminated or orphaned because its supervising holder process exited unexpectedly.</summary>
    HolderLost = 8,
    /// <summary>Terminated for exceeding its configured memory limit.</summary>
    MemoryLimitExceeded = 9,
    /// <summary>Terminated for exceeding its configured stdout or turn output limit.</summary>
    OutputLimitExceeded = 10,
}
