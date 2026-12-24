namespace AgentSdk.Nats.Serialization;

/// <summary>
/// RPC request payload for admitting a prompt turn on a distributed session.
/// </summary>
/// <param name="PromptText">Prompt text submitted to the session.</param>
/// <param name="ClientId">Optional initiating client identifier for live delta fanout.</param>
/// <param name="PromptKey">Optional client-supplied idempotency key.</param>
/// <param name="SenderId">Optional sender identity for governed agent-to-agent messages.</param>
/// <param name="HopCount">Current governance hop count.</param>
public sealed record NatsSessionSendRequest(
    string PromptText,
    string? ClientId,
    string? PromptKey,
    string? SenderId,
    int HopCount);
