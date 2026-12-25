namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Policy bounds enforced by <see cref="IAgentGovernor"/> across delegation trees and peer messages.
/// </summary>
public sealed record GovernorPolicy
{
    /// <summary>Gets the maximum allowed delegation depth from the root session.</summary>
    public int MaxDepth { get; init; } = 3;

    /// <summary>Gets the maximum allowed concurrent fan-out of active child sessions per parent.</summary>
    public int MaxFanOut { get; init; } = 8;

    /// <summary>Gets the maximum allowed hop count between agents before a human reply or stage reset.</summary>
    public int MaxHops { get; init; } = 6;

    /// <summary>
    /// Gets an optional peer ACL map keyed by sender agent slug, where each value specifies
    /// the permitted recipient agent slugs. For peer messaging, when <see langword="null"/> or empty,
    /// all peer messages are denied by default (fail-closed) unless explicitly allowlisted.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>>? AllowedPeerSlugs { get; init; }

    /// <summary>Gets a value indicating whether an agent session may send a message to itself.</summary>
    public bool AllowSelfSend { get; init; }

    /// <summary>
    /// Gets a value indicating whether autonomous approvals are permitted without explicit human confirmation.
    /// Defaults to <see langword="false"/> (proposal-first fail-closed autonomy).
    /// </summary>
    public bool AllowAutonomousApproval { get; init; }
}
