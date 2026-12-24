using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Represents an active account lease acquired from an <see cref="IAccountPool"/>.
/// </summary>
/// <param name="Provider">The harness provider identifier.</param>
/// <param name="AccountId">The leased account slot identifier.</param>
/// <param name="LeaseId">The unique identifier of this lease.</param>
/// <param name="AcquiredAtUtc">The UTC timestamp when the lease was acquired.</param>
public sealed record AccountLease(
    AgentProviderId Provider,
    AccountId AccountId,
    Guid LeaseId,
    DateTimeOffset AcquiredAtUtc);
