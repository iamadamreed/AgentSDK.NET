namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire envelope reporting the outcome of executing an effect.
/// </summary>
public sealed record EffectWireResult
{
    /// <summary>Gets the identifier of the effect that was executed.</summary>
    public required string EffectId { get; init; }

    /// <summary>Gets the idempotency key matching the original effect envelope.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Gets a value indicating whether effect execution succeeded.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Gets the optional serialized JSON output body.</summary>
    public string? OutputJson { get; init; }

    /// <summary>Gets the optional error description when execution failed.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the timestamp at which effect execution completed.</summary>
    public DateTimeOffset CompletedAtUtc { get; init; }

    /// <summary>Gets structured gate findings emitted by the effect.</summary>
    public IReadOnlyList<GateFindingWireItem> Findings { get; init; } = [];
}
