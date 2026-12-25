namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Lenient fallback event preserving unrecognized wire discriminators or payloads during rolling upgrades.
/// </summary>
public sealed record UnknownAgentEvent : AgentEvent
{
    /// <summary>Gets the unrecognized wire type discriminator or envelope tag.</summary>
    public required string RawDiscriminator { get; init; }

    /// <summary>Gets the optional preserved raw JSON payload text for diagnostics or forwarding.</summary>
    public string? RawPayloadJson { get; init; }
}
