namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Message retention policy for a JetStream stream.
/// </summary>
public enum StreamRetention
{
    /// <summary>Retain messages until age, count, or byte limits expire.</summary>
    Limits = 0,

    /// <summary>Retain messages while at least one consumer holds interest.</summary>
    Interest = 1,

    /// <summary>Delete each message as soon as a consumer acknowledges it.</summary>
    WorkQueue = 2,
}
