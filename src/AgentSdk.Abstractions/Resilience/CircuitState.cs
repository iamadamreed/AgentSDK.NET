namespace AgentSdk.Abstractions.Resilience;

/// <summary>
/// Represents the operational state of a crash-loop circuit breaker.
/// </summary>
public enum CircuitState
{
    /// <summary>Normal operation; attempts are permitted.</summary>
    Closed = 0,
    /// <summary>Tripped after repeated failures or fast crashes; attempts are blocked until cooldown expires.</summary>
    Open = 1,
    /// <summary>Cooldown elapsed; a single probe attempt is allowed to test recovery.</summary>
    HalfOpen = 2,
}
