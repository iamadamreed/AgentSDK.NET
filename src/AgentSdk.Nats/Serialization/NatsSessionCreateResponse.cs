using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// RPC response payload returned after creating a distributed session.
/// </summary>
/// <param name="Snapshot">The created session snapshot, when successful.</param>
/// <param name="OwnerWorkerId">The worker identifier currently owning the session.</param>
/// <param name="Error">Optional structured error on failure.</param>
public sealed record NatsSessionCreateResponse(
    SessionSnapshot? Snapshot,
    string? OwnerWorkerId,
    NatsRpcError? Error);
