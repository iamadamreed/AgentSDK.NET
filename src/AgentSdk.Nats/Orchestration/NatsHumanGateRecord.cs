using AgentSdk.Mcp;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Durable human-in-the-loop gate record stored on <c>&lt;P&gt;_GATES</c> with per-subject retention
/// for <c>DeliverPolicy.LastPerSubject</c> replay to late-attaching user interfaces.
/// </summary>
public sealed record NatsHumanGateRecord
{
    /// <summary>Gets the durable interaction identifier.</summary>
    public required string InteractionId { get; init; }

    /// <summary>Gets the root run identifier owning this gate.</summary>
    public required string RunId { get; init; }

    /// <summary>Gets the originating session identifier.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the interaction kind (<c>"question"</c>, <c>"plan_approval"</c>, or <c>"approval"</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the gate status (<c>"pending"</c> or <c>"resolved"</c>).</summary>
    public required string Status { get; init; }

    /// <summary>Gets the question text, plan title, or action name presented to the responder.</summary>
    public required string Title { get; init; }

    /// <summary>Gets optional markdown body content (for example a proposed plan).</summary>
    public string? DetailsMarkdown { get; init; }

    /// <summary>Gets optional structured JSON details describing the pending action.</summary>
    public string? DetailsJson { get; init; }

    /// <summary>Gets optional selectable choices for <c>ask_human</c> interactions.</summary>
    public IReadOnlyList<HumanQuestionOption>? Options { get; init; }

    /// <summary>Gets a value indicating whether free-text answers are permitted.</summary>
    public bool AllowFreeText { get; init; }

    /// <summary>Gets the optional task DAG JSON attached to a plan approval request.</summary>
    public string? TaskDagJson { get; init; }

    /// <summary>Gets the resolution outcome once resolved.</summary>
    public string? Outcome { get; init; }

    /// <summary>Gets the optional chosen option identifier once resolved.</summary>
    public string? OptionId { get; init; }

    /// <summary>Gets the optional identity of the human or operator who resolved the gate.</summary>
    public string? ResolvedBy { get; init; }

    /// <summary>Gets optional feedback text or JSON submitted during resolution.</summary>
    public string? FeedbackJson { get; init; }

    /// <summary>Gets a value indicating whether resolving this gate requests a hop-count reset.</summary>
    public bool ResetHopCount { get; init; }

    /// <summary>Gets the UTC timestamp when this gate record was created.</summary>
    public DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>Gets the UTC timestamp when this gate record was resolved, if resolved.</summary>
    public DateTimeOffset? ResolvedAtUtc { get; init; }
}
