namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Flat wire DTO describing options for a session fork control command.
/// </summary>
/// <param name="ChildSessionId">Optional explicit child session identifier.</param>
/// <param name="AccountId">Optional sticky account override for the forked session.</param>
/// <param name="Reason">Optional human-readable fork reason.</param>
public sealed record SessionForkOptionsDto(
    string? ChildSessionId = null,
    string? AccountId = null,
    string? Reason = null);
