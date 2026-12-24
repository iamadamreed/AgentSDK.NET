using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// RPC response payload returned from a session control operation.
/// </summary>
/// <param name="Ok">Indicates whether the control command succeeded.</param>
/// <param name="Snapshot">Optional updated session snapshot.</param>
/// <param name="Error">Optional structured error on failure.</param>
public sealed record NatsSessionControlResponse(
    bool Ok,
    SessionSnapshot? Snapshot,
    NatsRpcError? Error);
