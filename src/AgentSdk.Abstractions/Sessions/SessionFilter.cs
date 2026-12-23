using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Filter criteria for listing sessions via <see cref="IAgentClient.ListSessionsAsync"/>.
/// </summary>
public sealed record SessionFilter
{
    /// <summary>Gets an optional provider filter.</summary>
    public AgentProviderId? Provider { get; init; }

    /// <summary>Gets an optional agent slug filter.</summary>
    public string? AgentSlug { get; init; }

    /// <summary>Gets an optional lifecycle state filter.</summary>
    public SessionState? State { get; init; }

    /// <summary>Gets an optional owning run filter.</summary>
    public RunId? RunId { get; init; }
}
