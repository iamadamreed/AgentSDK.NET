using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// KV record stored in <c>&lt;P&gt;_WORKERS</c> carrying a worker's capability advertisement and heartbeat timestamp.
/// </summary>
/// <param name="Advertisement">Point-in-time worker capability and slot advertisement.</param>
/// <param name="LastHeartbeatUtc">UTC timestamp when this heartbeat record was written.</param>
/// <param name="Os">Optional normalized OS token (for example <c>linux</c>, <c>macos</c>, <c>windows</c>).</param>
/// <param name="Profile">Optional logical profile token.</param>
public sealed record NatsWorkerHeartbeatRecord(
    WorkerCapabilityAdvertisement Advertisement,
    DateTimeOffset LastHeartbeatUtc,
    string? Os = null,
    string? Profile = null);
