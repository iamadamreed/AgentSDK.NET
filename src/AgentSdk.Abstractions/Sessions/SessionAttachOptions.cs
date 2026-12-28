namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Options controlling how a caller attaches to an existing session.
/// </summary>
public sealed record SessionAttachOptions
{
    /// <summary>Gets a value indicating whether to replay existing durable events when subscribing.</summary>
    public bool ReplayHistory { get; init; } = true;

    /// <summary>
    /// Gets optional session options used to restore launch settings and resolve per-session MCP servers
    /// on a cold reattach after a client or host restart.
    /// </summary>
    public AgentSessionOptions? SessionOptions { get; init; }
}
