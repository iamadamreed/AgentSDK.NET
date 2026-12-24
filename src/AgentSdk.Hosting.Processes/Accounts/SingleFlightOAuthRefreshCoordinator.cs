using System.Collections.Concurrent;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Single-flight OAuth refresh coordinator that serializes refreshes per provider account,
/// adopts already-committed updates, and latches <see cref="OAuthRefreshStatus.OutcomeUnknown"/> states fail-closed.
/// </summary>
public sealed class SingleFlightOAuthRefreshCoordinator : IOAuthRefreshCoordinator
{
    private readonly IAccountCredentialStore _store;
    private readonly ConcurrentDictionary<(string Provider, string AccountId), SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<(string Provider, string AccountId), string> _unknownOutcomeKeys = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleFlightOAuthRefreshCoordinator"/> class.
    /// </summary>
    /// <param name="store">Credential store used for pre-refresh reads and optimistic-concurrency commits.</param>
    public SingleFlightOAuthRefreshCoordinator(IAccountCredentialStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public async Task<OAuthRefreshResult> RefreshSingleFlightAsync(
        AgentProviderId provider,
        AccountId accountId,
        Func<AccountAuthMaterial?, CancellationToken, Task<OAuthRefreshResult>> refreshAction,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(refreshAction);

        (string Provider, string AccountId) key = (provider.Value, accountId.Value);
        AccountAuthMaterial? entryMaterial = await _store.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);
        string? entryVersion = entryMaterial?.VersionTag;

        SemaphoreSlim gate = _gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_unknownOutcomeKeys.ContainsKey(key))
            {
                return new OAuthRefreshResult(
                    OAuthRefreshStatus.OutcomeUnknown,
                    Material: null,
                    ErrorMessage: "Previous OAuth refresh outcome is unknown; call ResetUnknownOutcome before retrying.");
            }

            AccountAuthMaterial? current = await _store.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);
            if (HasVersionAdvanced(entryVersion, current))
            {
                return new OAuthRefreshResult(OAuthRefreshStatus.AdoptedExisting, current);
            }

            OAuthRefreshResult result = await refreshAction(current, ct).ConfigureAwait(false);
            return await ProcessRefreshResultAsync(key, provider, accountId, current, result, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public void ResetUnknownOutcome(AgentProviderId provider, AccountId accountId)
    {
        _unknownOutcomeKeys.TryRemove((provider.Value, accountId.Value), out _);
    }

    private async Task<OAuthRefreshResult> ProcessRefreshResultAsync(
        (string Provider, string AccountId) key,
        AgentProviderId provider,
        AccountId accountId,
        AccountAuthMaterial? current,
        OAuthRefreshResult result,
        CancellationToken ct)
    {
        if (result.Status == OAuthRefreshStatus.OutcomeUnknown)
        {
            _unknownOutcomeKeys[key] = result.ErrorMessage ?? "OAuth refresh outcome is unknown.";
            return result;
        }

        if (result.Status != OAuthRefreshStatus.Refreshed || result.Material is null)
        {
            return result;
        }

        bool committed = await _store.TryCommitRefreshedAsync(result.Material, current?.VersionTag, ct)
            .ConfigureAwait(false);
        if (committed)
        {
            AccountAuthMaterial? persisted = await _store.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);
            return new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, persisted ?? result.Material);
        }

        AccountAuthMaterial? latest = await _store.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);
        return latest is not null
            ? new OAuthRefreshResult(OAuthRefreshStatus.AdoptedExisting, latest)
            : new OAuthRefreshResult(
                OAuthRefreshStatus.PreWireFailed,
                Material: null,
                ErrorMessage: "Failed to commit refreshed credentials due to a concurrent update.");
    }

    private static bool HasVersionAdvanced(string? entryVersion, AccountAuthMaterial? current)
    {
        return current?.VersionTag is not null
            && !string.Equals(entryVersion, current.VersionTag, StringComparison.Ordinal);
    }
}
