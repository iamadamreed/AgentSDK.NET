namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Backing storage tier for a JetStream stream, KV bucket, or object store bucket.
/// </summary>
public enum StreamStorage
{
    /// <summary>Persistent disk-backed storage.</summary>
    File = 0,

    /// <summary>Volatile in-memory storage (typically for ephemeral tests).</summary>
    Memory = 1,
}
