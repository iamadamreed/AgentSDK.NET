using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Handles synchronous guarded Behavior Tree branch decisions (<c>choose_branch</c>).
/// </summary>
public interface IBehaviorDecisionHandler
{
    /// <summary>Evaluates <paramref name="cue"/> against the session's active Behavior Tree guards.</summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="cue">Requested Behavior Tree cue.</param>
    /// <param name="payloadJson">Optional JSON event payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The branch decision result.</returns>
    Task<BehaviorDecisionResult> ChooseBranchAsync(
        SessionId sessionId,
        string cue,
        string? payloadJson,
        CancellationToken ct = default);
}
