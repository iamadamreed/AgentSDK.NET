using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Describes an available local or distributed worker node executing agent sessions.
/// </summary>
public sealed record WorkerNodeInfo
{
    /// <summary>Gets the worker identifier.</summary>
    public required WorkerId WorkerId { get; init; }

    /// <summary>Gets provider identifiers advertised by the worker.</summary>
    public IReadOnlyList<AgentProviderId> SupportedProviders { get; init; } = [];

    /// <summary>Gets placement tags advertised by the worker.</summary>
    public IReadOnlyList<string> PlacementTags { get; init; } = [];

    /// <summary>Gets host capability flags advertised by the worker.</summary>
    public IReadOnlyList<string> HostCapabilities { get; init; } = [];

    /// <summary>Gets maximum concurrent active turns.</summary>
    public int MaxConcurrency { get; init; }

    /// <summary>Gets currently occupied active turn slots.</summary>
    public int ActiveSlots { get; init; }

    /// <summary>Gets the UTC heartbeat timestamp.</summary>
    public DateTimeOffset LastHeartbeatUtc { get; init; }
}
