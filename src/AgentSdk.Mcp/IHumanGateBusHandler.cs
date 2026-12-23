using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Handles human-in-the-loop gate tools (<c>ask_human</c>, <c>submit_plan</c>, <c>request_approval</c>).
/// </summary>
public interface IHumanGateBusHandler
{
    /// <summary>
    /// Records a durable question interaction for a human responder.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="question">Question presented to the human.</param>
    /// <param name="options">Optional discrete choices.</param>
    /// <param name="allowFreeText">Whether free-text answers are accepted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The recorded interaction and yield message.</returns>
    Task<HumanGateYieldResult> AskHumanAsync(
        SessionId sessionId,
        string question,
        IReadOnlyList<HumanQuestionOption>? options,
        bool allowFreeText,
        CancellationToken ct = default);

    /// <summary>
    /// Records a durable plan approval request.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="title">Plan title.</param>
    /// <param name="planMarkdown">Markdown body of the proposed plan.</param>
    /// <param name="taskDagJson">Optional task DAG JSON document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The recorded interaction and yield message.</returns>
    Task<HumanGateYieldResult> SubmitPlanAsync(
        SessionId sessionId,
        string title,
        string planMarkdown,
        string? taskDagJson,
        CancellationToken ct = default);

    /// <summary>
    /// Records a durable approval request for a sensitive action.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="action">Action identifier requiring approval.</param>
    /// <param name="detailsJson">Structured JSON describing the proposed action.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The recorded interaction and yield message.</returns>
    Task<HumanGateYieldResult> RequestApprovalAsync(
        SessionId sessionId,
        string action,
        string detailsJson,
        CancellationToken ct = default);
}
