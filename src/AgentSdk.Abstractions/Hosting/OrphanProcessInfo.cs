using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Describes a discovered supervised process whose parent handle is no longer attached.
/// </summary>
/// <param name="SessionId">The owning session identifier.</param>
/// <param name="AgentEpoch">The monotonic agent process epoch for this session.</param>
/// <param name="Identity">The OS-level identity of the supervised process and optional holder.</param>
/// <param name="LeaseExpiresAtUtc">The UTC timestamp when the holder lease expires.</param>
/// <param name="IsAlive">A value indicating whether the supervised process is currently alive.</param>
/// <param name="StateDirectory">The optional state directory backing this supervised process.</param>
public sealed record OrphanProcessInfo(
    SessionId SessionId,
    ulong AgentEpoch,
    ProcessIdentity Identity,
    DateTimeOffset LeaseExpiresAtUtc,
    bool IsAlive,
    string? StateDirectory = null);
