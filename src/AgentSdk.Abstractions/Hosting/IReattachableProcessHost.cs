using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Extends <see cref="IProcessHost"/> with identity-verified reattachment and orphan discovery and reaping.
/// </summary>
public interface IReattachableProcessHost : IProcessHost
{
    /// <summary>
    /// Attempts to reattach to a previously launched supervised process using <paramref name="request"/>.
    /// </summary>
    /// <param name="request">The reattachment request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ISupervisedProcessHandle?> TryReattachAsync(ProcessReattachRequest request, CancellationToken ct = default);

    /// <summary>
    /// Enumerates supervised processes discovered on disk that are not currently attached to this host.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<OrphanProcessInfo>> EnumerateOrphansAsync(CancellationToken ct = default);

    /// <summary>
    /// Terminates and cleans up an orphaned supervised process identified by <paramref name="sessionId"/> and <paramref name="agentEpoch"/>.
    /// </summary>
    /// <param name="sessionId">The owning session identifier.</param>
    /// <param name="agentEpoch">The monotonic agent process epoch.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> ReapOrphanAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default);
}
