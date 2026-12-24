namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Categorizes failures raised by AgentSDK.NET components.
/// </summary>
public enum AgentErrorCode
{
    /// <summary>An unspecified error occurred.</summary>
    Unknown = 0,
    /// <summary>The requested CLI executable could not be found.</summary>
    CliNotFound = 1,
    /// <summary>Startup verification failed before entering ready state.</summary>
    StartupVerificationFailed = 2,
    /// <summary>A harness wire protocol violation occurred.</summary>
    ProtocolError = 3,
    /// <summary>The underlying agent process terminated unexpectedly.</summary>
    ProcessFailed = 4,
    /// <summary>The requested session identifier does not exist.</summary>
    SessionNotFound = 5,
    /// <summary>An optimistic concurrency conflict occurred on session state.</summary>
    SessionConflict = 6,
    /// <summary>The provider account exceeded a rate-limit or quota window.</summary>
    QuotaExceeded = 7,
    /// <summary>The run or session exceeded its configured spending or turn budget.</summary>
    BudgetExceeded = 8,
    /// <summary>The selected provider does not support a required capability.</summary>
    CapabilityNotSupported = 9,
    /// <summary>A tool or path action was denied by permission policy.</summary>
    PermissionDenied = 10,
    /// <summary>A message or spawn request violated governance bounds.</summary>
    GovernanceViolation = 11,
    /// <summary>The optional distributed transport fabric is unavailable.</summary>
    FabricUnavailable = 12,
    /// <summary>A deterministic or human stage gate rejected advancement.</summary>
    GateFailed = 13,
    /// <summary>Launching a process was blocked because the crash-loop circuit breaker is open.</summary>
    CircuitOpen = 14,
    /// <summary>The host admission controller rejected the launch due to resource pressure or concurrency limits.</summary>
    HostOverloaded = 15,
}
