namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Reason a session was permanently closed.
/// </summary>
public enum SessionCloseReason
{
    /// <summary>Completed normally.</summary>
    Completed = 1,
    /// <summary>Cancelled by caller or operator.</summary>
    Cancelled = 2,
    /// <summary>Closed after an unrecoverable failure.</summary>
    Failed = 3,
    /// <summary>Expired according to retention policy.</summary>
    RetentionExpired = 4,
}
