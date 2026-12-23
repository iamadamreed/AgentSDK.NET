using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Immutable governance envelope wrapping an inter-agent message with worker-stamped provenance,
/// recursion depth, hop budget, and remaining run budget.
/// </summary>
/// <param name="MessageId">Unique identifier for this message.</param>
/// <param name="RootRunId">Identifier of the root run owning the budget and cancellation tree.</param>
/// <param name="FromSession">Worker-stamped sending session identifier.</param>
/// <param name="FromAgentSlug">Worker-stamped sending agent slug.</param>
/// <param name="ToSession">Target recipient session identifier.</param>
/// <param name="ToAgentSlug">Target recipient agent slug.</param>
/// <param name="Depth">Delegation depth of the sender within the run tree.</param>
/// <param name="HopCount">Current agent-to-agent hop count since the last human reply or stage transition.</param>
/// <param name="RemainingBudgetUsd">Remaining USD budget carved for the root run or subtree.</param>
/// <param name="Content">Message body text.</param>
/// <param name="StampedAtUtc">UTC timestamp when the envelope was stamped.</param>
public sealed record GovernedEnvelope(
    string MessageId,
    RunId RootRunId,
    SessionId FromSession,
    string FromAgentSlug,
    SessionId ToSession,
    string ToAgentSlug,
    int Depth,
    int HopCount,
    decimal RemainingBudgetUsd,
    string Content,
    DateTimeOffset StampedAtUtc);
