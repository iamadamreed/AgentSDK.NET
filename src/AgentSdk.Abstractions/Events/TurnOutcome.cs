namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Classifies how a harness turn completed.
/// </summary>
public enum TurnOutcome
{
    /// <summary>Unspecified outcome.</summary>
    Unspecified = 0,
    /// <summary>Completed normally.</summary>
    Success = 1,
    /// <summary>Completed with a provider or execution error.</summary>
    Error = 2,
    /// <summary>Interrupted by explicit cancellation.</summary>
    Interrupted = 3,
    /// <summary>Stopped due to rate-limit or quota exhaustion.</summary>
    QuotaLimit = 4,
    /// <summary>Stopped because the turn cap was reached.</summary>
    MaxTurns = 5,
    /// <summary>Stopped because the USD budget cap was exceeded.</summary>
    BudgetExceeded = 6,
    /// <summary>Yielded cleanly via MCP Yield-and-Hibernate waiting for external input.</summary>
    Yielded = 7,
    /// <summary>Ended because the underlying process exited.</summary>
    ProcessExit = 8,
    /// <summary>Declined or refused by model safety or policy controls.</summary>
    Refusal = 9,
}
