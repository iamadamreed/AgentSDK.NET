using System.Collections.Frozen;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Point-in-time capability, slot, heartbeat, and account-throttle advertisement published by a worker.
/// </summary>
public sealed record WorkerCapabilityAdvertisement
{
    /// <summary>Gets the unique worker identifier.</summary>
    public required WorkerId WorkerId { get; init; }

    /// <summary>Gets the providers supported on this worker.</summary>
    public IReadOnlyList<AgentProviderId> SupportedProviders { get; init; } = [];

    /// <summary>Gets placement tags advertised by this worker.</summary>
    public IReadOnlyList<string> PlacementTags { get; init; } = [];

    /// <summary>Gets probed CLI toolchains installed on this worker.</summary>
    public IReadOnlyList<InstalledToolchain> InstalledToolchains { get; init; } = [];

    /// <summary>Gets host-specific capability flags (e.g. <c>bw-daemon-socket</c>) exposed by this worker.</summary>
    public IReadOnlyList<string> HostCapabilities { get; init; } = [];

    /// <summary>Gets the maximum concurrent work slots allowed on this worker.</summary>
    public int MaxConcurrency { get; init; } = 1;

    /// <summary>Gets the number of currently occupied execution slots.</summary>
    public int ActiveSlots { get; init; }

    /// <summary>Gets the UTC timestamp at which this worker's heartbeat expires.</summary>
    public required DateTimeOffset HeartbeatExpiresAtUtc { get; init; }

    /// <summary>Gets accounts currently known by this worker to be quota-throttled.</summary>
    [JsonConverter(typeof(ReadOnlySetAccountIdJsonConverter))]
    public IReadOnlySet<AccountId> ThrottledAccounts { get; init; } = FrozenSet<AccountId>.Empty;
}
