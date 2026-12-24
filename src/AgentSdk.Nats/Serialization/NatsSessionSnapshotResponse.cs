using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// RPC response payload carrying a session snapshot or error.
/// </summary>
/// <param name="Snapshot">The requested session snapshot, when available.</param>
/// <param name="Error">Optional structured error on failure.</param>
public sealed record NatsSessionSnapshotResponse(
    SessionSnapshot? Snapshot,
    NatsRpcError? Error);
