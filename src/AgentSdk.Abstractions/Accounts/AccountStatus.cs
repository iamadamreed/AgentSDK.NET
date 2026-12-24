namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Represents the scheduling eligibility status of an account slot within an account pool.
/// </summary>
public enum AccountStatus
{
    /// <summary>The account is eligible to accept new session leases.</summary>
    Ready = 0,

    /// <summary>The account is temporarily rate-limited or cooling down until a retry timestamp.</summary>
    CoolingDown = 1,

    /// <summary>The account is administratively paused.</summary>
    Paused = 2,

    /// <summary>The account requires interactive sign-in or re-authentication.</summary>
    SignedOut = 3,

    /// <summary>The account has been marked unhealthy after repeated failures.</summary>
    Unhealthy = 4,
}
