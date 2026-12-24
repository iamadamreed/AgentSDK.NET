namespace AgentSdk.Abstractions.Resilience;

/// <summary>
/// Tracks an admitted attempt against a crash-loop circuit breaker generation.
/// </summary>
/// <param name="Key">The circuit partition key.</param>
/// <param name="Generation">The monotonic circuit generation when the lease was issued.</param>
/// <param name="AcquiredAtUtc">The UTC timestamp when the attempt was admitted.</param>
/// <param name="IsHalfOpenProbe">Whether this lease represents the single half-open recovery probe.</param>
public sealed record CircuitLease(
    string Key,
    long Generation,
    DateTimeOffset AcquiredAtUtc,
    bool IsHalfOpenProbe);
