using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Chains multiple <see cref="IAccountCredentialStore"/> instances, resolving the first match
/// and returning the sorted union of discovered accounts.
/// </summary>
public sealed class CompositeAccountCredentialStore : IAccountCredentialStore
{
    private readonly IAccountCredentialStore[] _stores;

    /// <summary>
    /// Initializes a new instance of the <see cref="CompositeAccountCredentialStore"/> class.
    /// </summary>
    /// <param name="stores">Ordered stores consulted for resolution, enumeration, and commits.</param>
    public CompositeAccountCredentialStore(IReadOnlyList<IAccountCredentialStore> stores)
    {
        ArgumentNullException.ThrowIfNull(stores);

        IAccountCredentialStore[] copy = new IAccountCredentialStore[stores.Count];
        for (int i = 0; i < stores.Count; i++)
        {
            copy[i] = stores[i] ?? throw new ArgumentException("Store list must not contain null entries.", nameof(stores));
        }

        _stores = copy;
    }

    /// <inheritdoc />
    public async ValueTask<AccountAuthMaterial?> ResolveAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        foreach (IAccountCredentialStore store in _stores)
        {
            ct.ThrowIfCancellationRequested();
            AccountAuthMaterial? match = await store.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AccountId>> ListAccountsAsync(
        AgentProviderId provider,
        CancellationToken ct = default)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<AccountId> merged = [];

        foreach (IAccountCredentialStore store in _stores)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<AccountId> accounts = await store.ListAccountsAsync(provider, ct).ConfigureAwait(false);
            foreach (AccountId accountId in accounts)
            {
                if (seen.Add(accountId.Value))
                {
                    merged.Add(accountId);
                }
            }
        }

        merged.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        return merged;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryCommitRefreshedAsync(
        AccountAuthMaterial updated,
        string? expectedVersionTag,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updated);

        foreach (IAccountCredentialStore store in _stores)
        {
            ct.ThrowIfCancellationRequested();
            if (await store.TryCommitRefreshedAsync(updated, expectedVersionTag, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }
}
