namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Guards host concurrency, memory, and disk capacity before spawning new agent processes.
/// </summary>
public interface IHostAdmissionController
{
    /// <summary>
    /// Attempts to acquire a process slot after verifying host resource headroom.
    /// </summary>
    /// <param name="workingDirectory">The child process working directory to probe for disk capacity.</param>
    /// <param name="tempDirectory">The optional temporary directory to probe for disk capacity.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<AdmissionDecision> TryAdmitProcessAsync(
        string workingDirectory,
        string? tempDirectory,
        CancellationToken ct = default);

    /// <summary>
    /// Releases a previously admitted process slot.
    /// </summary>
    void ReleaseProcessSlot();
}
