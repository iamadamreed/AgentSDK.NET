namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Options controlling how a caller attaches to an existing session.
/// </summary>
public sealed record SessionAttachOptions
{
    /// <summary>Gets a value indicating whether to replay existing durable events when subscribing.</summary>
    public bool ReplayHistory { get; init; } = true;
}
