using System.Globalization;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Default <see cref="IAgentGovernor"/> enforcing depth, fan-out, hop budgets,
/// roster ACLs, unforgeable provenance, and positive budget carving.
/// </summary>
/// <remarks>
/// <see cref="AuthorizeMessage"/> verifies that <see cref="GovernedEnvelope.FromAgentSlug"/>
/// matches the authenticated sender slug so agents cannot spoof provenance. Hop counts accumulate
/// monotonically and are reset to <c>0</c> exclusively via <see cref="ResetHopCountForStageOrHuman"/>.
/// <see cref="AuthorizeSpawn"/> denies zero/negative budgets and budgets exceeding the parent's
/// <see cref="BudgetSpec.MaxCostUsd"/>.
/// </remarks>
public sealed class AgentGovernor : IAgentGovernor
{
    private readonly GovernorPolicy _policy;

    /// <summary>
    /// Initializes a new instance of <see cref="AgentGovernor"/>.
    /// </summary>
    /// <param name="policy">Optional governor policy; defaults to <see cref="GovernorPolicy"/> defaults.</param>
    public AgentGovernor(GovernorPolicy? policy = null)
    {
        _policy = policy ?? new GovernorPolicy();
    }

    /// <summary>
    /// Gets the active governor policy.
    /// </summary>
    public GovernorPolicy Policy => _policy;

    /// <inheritdoc />
    public GovernanceDecision AuthorizeMessage(GovernedEnvelope envelope, AgentPackage sender)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(sender);

        // Prevent sender spoofing by binding envelope provenance to the authenticated AgentPackage.
        if (!string.Equals(envelope.FromAgentSlug, sender.Slug, StringComparison.Ordinal))
        {
            return GovernanceDecision.Deny(
                $"Provenance mismatch: envelope sender '{envelope.FromAgentSlug}' does not match authenticated agent '{sender.Slug}'.");
        }

        if (string.IsNullOrWhiteSpace(envelope.ToAgentSlug))
        {
            return GovernanceDecision.Deny("Target agent slug must not be empty.");
        }

        if (!_policy.AllowSelfSend && envelope.FromSession == envelope.ToSession)
        {
            return GovernanceDecision.Deny(
                $"Self-send from session '{envelope.FromSession}' is disabled by governor policy.");
        }

        GovernanceDecision? boundsDenial = ValidateMessageBounds(envelope);
        if (boundsDenial is not null)
        {
            return boundsDenial;
        }

        if (!IsPeerAllowed(envelope.FromAgentSlug, envelope.ToAgentSlug))
        {
            return GovernanceDecision.Deny(
                $"Peer messaging from '{envelope.FromAgentSlug}' to '{envelope.ToAgentSlug}' is denied by roster ACL.");
        }

        return GovernanceDecision.Permit;
    }

    /// <inheritdoc />
    public GovernanceDecision AuthorizeSpawn(
        SessionId parent,
        AgentPackage parentAgent,
        AgentPackage targetAgent,
        int currentDepth,
        int activeFanOut,
        decimal requestedBudgetUsd)
    {
        ArgumentNullException.ThrowIfNull(parentAgent);
        ArgumentNullException.ThrowIfNull(targetAgent);

        GovernanceDecision? policyDenial = ValidateSpawnPolicy(parentAgent, targetAgent);
        if (policyDenial is not null)
        {
            return policyDenial;
        }

        return ValidateSpawnLimits(parent, parentAgent, currentDepth, activeFanOut, requestedBudgetUsd);
    }

    private GovernanceDecision? ValidateMessageBounds(GovernedEnvelope envelope)
    {
        if (envelope.Depth < 0)
        {
            return GovernanceDecision.Deny("Message depth cannot be negative.");
        }

        if (envelope.Depth > _policy.MaxDepth)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Message depth {envelope.Depth} exceeds maximum allowed depth {_policy.MaxDepth}."));
        }

        if (envelope.HopCount < 0)
        {
            return GovernanceDecision.Deny("Message hop count cannot be negative.");
        }

        if (envelope.HopCount >= _policy.MaxHops)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Message hop count {envelope.HopCount} reached maximum allowed hops {_policy.MaxHops}."));
        }

        if (envelope.RemainingBudgetUsd <= 0m)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Remaining budget {envelope.RemainingBudgetUsd:0.####} USD must be positive."));
        }

        return null;
    }

    private GovernanceDecision? ValidateSpawnPolicy(AgentPackage parentAgent, AgentPackage targetAgent)
    {
        if (!parentAgent.Subagents.AllowDelegation)
        {
            return GovernanceDecision.Deny(
                $"Agent '{parentAgent.Slug}' is not permitted to delegate to subagents.");
        }

        if (!parentAgent.Subagents.AllowCrossModelDelegation
            && parentAgent.Model.PreferredProvider is { } parentProvider
            && targetAgent.Model.PreferredProvider is { } targetProvider
            && parentProvider != targetProvider)
        {
            return GovernanceDecision.Deny(
                $"Cross-model delegation from '{parentProvider}' to '{targetProvider}' is disabled for '{parentAgent.Slug}'.");
        }

        if (parentAgent.Subagents.AllowedSubagents.Count > 0
            && !ContainsOrdinal(parentAgent.Subagents.AllowedSubagents, targetAgent.Slug))
        {
            return GovernanceDecision.Deny(
                $"Agent '{parentAgent.Slug}' is not allowed to spawn target subagent '{targetAgent.Slug}'.");
        }

        if (!IsPeerAllowed(parentAgent.Slug, targetAgent.Slug))
        {
            return GovernanceDecision.Deny(
                $"Spawning '{targetAgent.Slug}' from '{parentAgent.Slug}' is denied by roster ACL.");
        }

        return null;
    }

    private GovernanceDecision ValidateSpawnLimits(
        SessionId parent,
        AgentPackage parentAgent,
        int currentDepth,
        int activeFanOut,
        decimal requestedBudgetUsd)
    {
        if (currentDepth < 0)
        {
            return GovernanceDecision.Deny("Current depth cannot be negative.");
        }

        int effectiveMaxDepth = Math.Min(_policy.MaxDepth, parentAgent.Subagents.MaxDepth);
        if (currentDepth + 1 > effectiveMaxDepth)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Spawning child from depth {currentDepth} would exceed maximum depth {effectiveMaxDepth}."));
        }

        if (activeFanOut < 0)
        {
            return GovernanceDecision.Deny("Active fan-out cannot be negative.");
        }

        if (activeFanOut >= _policy.MaxFanOut)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Active fan-out {activeFanOut} for session '{parent}' reached maximum allowed fan-out {_policy.MaxFanOut}."));
        }

        if (requestedBudgetUsd <= 0m)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Requested child budget {requestedBudgetUsd:0.####} USD must be positive."));
        }

        if (parentAgent.Budgets.MaxCostUsd is { } parentMaxCost && requestedBudgetUsd > parentMaxCost)
        {
            return GovernanceDecision.Deny(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Requested child budget {requestedBudgetUsd:0.####} USD exceeds parent max cost {parentMaxCost:0.####} USD."));
        }

        return GovernanceDecision.Permit;
    }

    /// <summary>
    /// Resets <see cref="GovernedEnvelope.HopCount"/> to <c>0</c> exclusively after an authenticated
    /// human reply or an explicit statechart stage transition.
    /// </summary>
    /// <param name="envelope">The envelope whose hop count should be reset.</param>
    /// <returns>A copy of <paramref name="envelope"/> with <see cref="GovernedEnvelope.HopCount"/> set to <c>0</c>.</returns>
    public static GovernedEnvelope ResetHopCountForStageOrHuman(GovernedEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return envelope with { HopCount = 0 };
    }

    private bool IsPeerAllowed(string fromSlug, string toSlug)
    {
        if (_policy.AllowedPeerSlugs is null)
        {
            return true;
        }

        return _policy.AllowedPeerSlugs.TryGetValue(fromSlug, out IReadOnlySet<string>? allowedPeers)
            && allowedPeers.Contains(toSlug);
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> values, string target)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], target, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
