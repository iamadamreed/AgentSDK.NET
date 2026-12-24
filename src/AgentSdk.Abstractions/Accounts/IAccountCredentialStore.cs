using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Resolves and persists credential material for provider account slots.
/// </summary>
public interface IAccountCredentialStore
{
    /// <summary>
    /// Resolves authentication material for the specified provider account, or <see langword="null"/> if not found.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The resolved authentication material, or <see langword="null"/>.</returns>
    ValueTask<AccountAuthMaterial?> ResolveAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default);

    /// <summary>
    /// Lists known account slot identifiers for the specified provider.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The ordered list of configured account identifiers.</returns>
    ValueTask<IReadOnlyList<AccountId>> ListAccountsAsync(
        AgentProviderId provider,
        CancellationToken ct = default);

    /// <summary>
    /// Attempts to commit refreshed credential material using optimistic concurrency on <paramref name="expectedVersionTag"/>.
    /// </summary>
    /// <param name="updated">The refreshed authentication material to store.</param>
    /// <param name="expectedVersionTag">The expected prior version tag, or <see langword="null"/> if unknown.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns><see langword="true"/> if the update was committed; otherwise <see langword="false"/>.</returns>
    ValueTask<bool> TryCommitRefreshedAsync(
        AccountAuthMaterial updated,
        string? expectedVersionTag,
        CancellationToken ct = default) => ValueTask.FromResult(false);
}
