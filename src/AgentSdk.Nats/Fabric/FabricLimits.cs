namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Explicit sentinel values for fail-closed JetStream stream, KV bucket, and object-store specifications.
/// </summary>
public static class FabricLimits
{
    /// <summary>
    /// Explicitly opts into an unbounded byte, message, or size limit instead of leaving a limit omitted (<c>0</c>).
    /// </summary>
    public const long Unlimited = -1;

    /// <summary>
    /// Explicitly opts into an unbounded age or TTL limit instead of leaving a duration omitted (<see cref="TimeSpan.Zero"/>).
    /// </summary>
    public static readonly TimeSpan UnlimitedDuration = TimeSpan.FromTicks(-1);
}
