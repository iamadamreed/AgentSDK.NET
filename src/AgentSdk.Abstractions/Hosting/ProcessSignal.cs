namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Platform-neutral termination and interruption signals for supervised child processes.
/// </summary>
public enum ProcessSignal
{
    /// <summary>Interrupts the current operation (equivalent to <c>SIGINT</c>).</summary>
    Interrupt = 1,
    /// <summary>Requests graceful termination (equivalent to <c>SIGTERM</c>).</summary>
    Terminate = 2,
    /// <summary>Forces immediate termination (equivalent to <c>SIGKILL</c>).</summary>
    Kill = 3,
}
