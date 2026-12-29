namespace AgentSdk.WorkQueue;

/// <summary>
/// Routing strategy determining how a <see cref="WorkItem"/> is matched to a worker node.
/// </summary>
public enum RoutingMode
{
    /// <summary>
    /// Pins work to <see cref="WorkItem.PreferredWorkerId"/> with automatic failover to matching
    /// capability-pool workers when the preferred worker's heartbeat expires.
    /// </summary>
    HostAffinity = 1,

    /// <summary>
    /// Dispatches work to any healthy worker matching placement tags, toolchains,
    /// host capabilities, provider requirements, and available concurrency slots.
    /// </summary>
    CapabilityPool = 2,

    /// <summary>
    /// Pins work strictly to <see cref="WorkItem.PreferredWorkerId"/> with zero failover,
    /// even when the preferred worker's heartbeat expires.
    /// </summary>
    StrictHost = 3,
}
