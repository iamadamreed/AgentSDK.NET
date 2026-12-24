namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Overflow discard policy applied when a JetStream stream reaches a configured limit.
/// </summary>
public enum StreamDiscard
{
    /// <summary>Evict oldest messages to accept new publishes.</summary>
    Old = 0,

    /// <summary>Reject new publishes until capacity frees up.</summary>
    New = 1,
}
