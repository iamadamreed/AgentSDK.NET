using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Session.Storage;

/// <summary>
/// Append-only durable event journal for agent sessions supporting optimistic CAS and replay-to-live watching.
/// </summary>
public interface ISessionJournal
{
    /// <summary>
    /// Appends a durable event to the session journal with optional optimistic concurrency check.
    /// </summary>
    /// <param name="evt">The event to append.</param>
    /// <param name="expectedLastSequence">Optional expected current last sequence for CAS.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persisted event with its assigned contiguous sequence number.</returns>
    Task<AgentEvent> AppendAsync(
        AgentEvent evt,
        ulong? expectedLastSequence = null,
        CancellationToken ct = default);

    /// <summary>
    /// Reads durable events strictly after <paramref name="afterSequence"/>.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="afterSequence">Exclusive lower bound sequence cursor.</param>
    /// <param name="maxCount">Maximum number of events to return.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<AgentEvent>> ReadRangeAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        int maxCount = 1000,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the latest durable sequence number for the given session, or <c>0</c> if empty.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ulong> GetLastSequenceAsync(SessionId sessionId, CancellationToken ct = default);

    /// <summary>
    /// Replays durable events strictly after <paramref name="afterSequence"/>, then streams live events.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="afterSequence">Exclusive lower bound sequence cursor.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<AgentEvent> WatchAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        CancellationToken ct = default);
}
