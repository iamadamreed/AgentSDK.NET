namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Identifies whether a turn was initiated by a caller prompt or autonomously by the harness runtime.
/// </summary>
public enum TurnOrigin
{
    /// <summary>Initiated by an explicit caller prompt.</summary>
    User = 0,

    /// <summary>Initiated autonomously by the harness runtime (for example, after a background task completes).</summary>
    Autonomous = 1,
}
