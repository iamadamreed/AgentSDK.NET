using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Abstracts spawning, supervising, and optionally reattaching to isolated agent CLI processes.
/// </summary>
public interface IProcessHost
{
    /// <summary>
    /// Launches a child process according to <paramref name="request"/>.
    /// </summary>
    /// <param name="request">The launch request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default);

    /// <summary>
    /// Attempts to reattach to a previously launched process for crash-survival hosts.
    /// </summary>
    /// <param name="sessionId">The owning session identifier.</param>
    /// <param name="agentEpoch">The monotonic agent process epoch.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default);
}
