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
}
