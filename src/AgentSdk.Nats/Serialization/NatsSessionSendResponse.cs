using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// RPC response payload returned after executing or rejecting a turn send.
/// </summary>
/// <param name="Result">The completed or yielded turn result, when successful.</param>
/// <param name="Error">Optional structured error on failure.</param>
public sealed record NatsSessionSendResponse(
    TurnResult? Result,
    NatsRpcError? Error)
{
    /// <summary>Gets the optional updated session snapshot after executing the turn.</summary>
    public SessionSnapshot? Snapshot { get; init; }
}
