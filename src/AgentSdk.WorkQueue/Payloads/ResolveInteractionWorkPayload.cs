namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>session.resolve_interaction</c> waking a session after human-gate resolution.
/// </summary>
/// <param name="RunId">Root run identifier owning the gate.</param>
/// <param name="SessionId">Session identifier to resume.</param>
/// <param name="InteractionId">Identifier of the resolved human interaction.</param>
/// <param name="Outcome">Resolution outcome label.</param>
/// <param name="OptionId">Optional selected option identifier.</param>
/// <param name="ResolvedBy">Optional identity of the human resolver.</param>
/// <param name="FeedbackJson">Optional raw JSON feedback payload.</param>
/// <param name="ResetHopCount">Whether the session's governance hop counter should be reset.</param>
public sealed record ResolveInteractionWorkPayload(
    string RunId,
    string SessionId,
    string InteractionId,
    string Outcome,
    string? OptionId,
    string? ResolvedBy,
    string? FeedbackJson,
    bool ResetHopCount);
