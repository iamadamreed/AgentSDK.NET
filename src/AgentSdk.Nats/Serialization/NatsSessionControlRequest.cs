using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// RPC request payload for session control operations (cancel, sleep, close, resolve, fork).
/// </summary>
/// <param name="Command">Logical control command name.</param>
/// <param name="Reason">Optional reason text.</param>
/// <param name="Resolution">Optional interaction resolution payload.</param>
/// <param name="Fork">Optional fork parameters.</param>
public sealed record NatsSessionControlRequest(
    string Command,
    string? Reason = null,
    InteractionResolution? Resolution = null,
    SessionForkOptionsDto? Fork = null);
