using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Enforces depth, fan-out, hop budget, provenance, roster ACL, and budget-carving invariants
/// for multi-agent messaging and subagent spawning.
/// </summary>
public interface IAgentGovernor
{
    /// <summary>
    /// Authorizes an inter-agent message envelope against the authenticated sender package and policy.
    /// </summary>
    /// <param name="envelope">The worker-stamped message envelope.</param>
    /// <param name="sender">The authenticated sender agent package.</param>
    /// <returns>The authorization decision.</returns>
    GovernanceDecision AuthorizeMessage(GovernedEnvelope envelope, AgentPackage sender);

    /// <summary>
    /// Authorizes spawning a child subagent from a parent session.
    /// </summary>
    /// <param name="parent">The parent session identifier.</param>
    /// <param name="parentAgent">The parent agent package.</param>
    /// <param name="targetAgent">The target child agent package.</param>
    /// <param name="currentDepth">The current depth of <paramref name="parent"/>.</param>
    /// <param name="activeFanOut">The number of currently active children under <paramref name="parent"/>.</param>
    /// <param name="requestedBudgetUsd">The positive USD budget carved for the child session.</param>
    /// <returns>The authorization decision.</returns>
    GovernanceDecision AuthorizeSpawn(
        SessionId parent,
        AgentPackage parentAgent,
        AgentPackage targetAgent,
        int currentDepth,
        int activeFanOut,
        decimal requestedBudgetUsd);
}
