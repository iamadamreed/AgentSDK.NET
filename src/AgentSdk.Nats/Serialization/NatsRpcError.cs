namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Structured error payload returned by Core NATS session RPC handlers.
/// </summary>
/// <param name="Code">Stable machine-readable error code.</param>
/// <param name="Message">Human-readable failure detail.</param>
public sealed record NatsRpcError(string Code, string Message);
