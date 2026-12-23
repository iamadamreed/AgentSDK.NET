using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Session.Storage;

/// <summary>
/// Persists and queries materialized <see cref="SessionSnapshot"/> projections.
/// </summary>
public interface ISessionRegistry
{
    /// <summary>
    /// Saves or updates a session snapshot projection.
    /// </summary>
    /// <param name="snapshot">The snapshot to store.</param>
    /// <param name="ct">Cancellation token.</param>
    Task SaveAsync(SessionSnapshot snapshot, CancellationToken ct = default);

    /// <summary>
    /// Retrieves a session snapshot by identifier, or <see langword="null"/> if absent.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<SessionSnapshot?> GetAsync(SessionId sessionId, CancellationToken ct = default);

    /// <summary>
    /// Lists persisted session summaries matching an optional filter.
    /// </summary>
    /// <param name="filter">Optional filter criteria.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<SessionSummary>> ListAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default);

    /// <summary>
    /// Removes a session snapshot from the registry.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> DeleteAsync(SessionId sessionId, CancellationToken ct = default);
}
