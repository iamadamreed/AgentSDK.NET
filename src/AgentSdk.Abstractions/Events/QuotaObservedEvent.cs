using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records provider account quota or rate-limit status observed during execution.
/// </summary>
public sealed record QuotaObservedEvent : AgentEvent
{
    /// <summary>Gets the harness provider identifier.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the account slot identifier.</summary>
    public required AccountId AccountId { get; init; }

    /// <summary>Gets the quota status (<c>"allowed"</c>, <c>"warning"</c>, or <c>"rejected"</c>).</summary>
    public required string Status { get; init; }

    /// <summary>Gets the optional limiting window label.</summary>
    public string? LimitingWindow { get; init; }

    /// <summary>Gets optional utilization fraction in <c>[0, 1]</c>.</summary>
    public double? Utilization { get; init; }

    /// <summary>Gets the optional UTC reset timestamp.</summary>
    public DateTimeOffset? ResetsAtUtc { get; init; }
}
