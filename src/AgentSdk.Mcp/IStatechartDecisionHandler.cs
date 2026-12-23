using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Handles synchronous guarded statechart transition decisions (<c>choose_transition</c>).
/// </summary>
public interface IStatechartDecisionHandler
{
    /// <summary>
    /// Evaluates <paramref name="transitionEvent"/> against the session's active statechart guards.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="transitionEvent">Requested statechart event name.</param>
    /// <param name="payloadJson">Optional JSON event payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The transition decision result.</returns>
    Task<StatechartDecisionResult> ChooseTransitionAsync(
        SessionId sessionId,
        string transitionEvent,
        string? payloadJson,
        CancellationToken ct = default);
}
