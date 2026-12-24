using System.Globalization;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Thread-safe in-memory <see cref="IAccountCredentialStore"/> suitable for testing and ephemeral hosts.
/// </summary>
public sealed class InMemoryAccountCredentialStore : IAccountCredentialStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Dictionary<string, AccountAuthMaterial>> _entries = new(StringComparer.Ordinal);
    private long _nextVersion;

    /// <summary>
    /// Stores or replaces credential material for the specified provider account slot,
    /// assigning a monotonic <see cref="AccountAuthMaterial.VersionTag"/> when unset or on update.
    /// </summary>
    /// <param name="material">The credential material to store defensively.</param>
    public void Set(AccountAuthMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);

        lock (_gate)
        {
            if (!_entries.TryGetValue(material.Provider.Value, out Dictionary<string, AccountAuthMaterial>? providerEntries))
            {
                providerEntries = new Dictionary<string, AccountAuthMaterial>(StringComparer.Ordinal);
                _entries[material.Provider.Value] = providerEntries;
            }

            bool exists = providerEntries.ContainsKey(material.AccountId.Value);
            string versionTag;
            if (!exists && !string.IsNullOrWhiteSpace(material.VersionTag))
            {
                versionTag = material.VersionTag;
                ObserveVersionTagLocked(versionTag);
            }
            else
            {
                string? previousTag = exists ? providerEntries[material.AccountId.Value].VersionTag : null;
                versionTag = NextVersionLocked(previousTag);
            }

            providerEntries[material.AccountId.Value] = CloneMaterial(material, versionTag);
        }
    }

    /// <summary>
    /// Removes credential material for the specified provider account slot.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <returns><see langword="true"/> if an entry was removed; otherwise <see langword="false"/>.</returns>
    public bool Remove(AgentProviderId provider, AccountId accountId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(provider.Value, out Dictionary<string, AccountAuthMaterial>? providerEntries))
            {
                return false;
            }

            bool removed = providerEntries.Remove(accountId.Value);
            if (providerEntries.Count == 0)
            {
                _entries.Remove(provider.Value);
            }

            return removed;
        }
    }

    /// <inheritdoc />
    public ValueTask<AccountAuthMaterial?> ResolveAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AccountAuthMaterial?>(ct);
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(provider.Value, out Dictionary<string, AccountAuthMaterial>? providerEntries)
                && providerEntries.TryGetValue(accountId.Value, out AccountAuthMaterial? material))
            {
                return ValueTask.FromResult<AccountAuthMaterial?>(CloneMaterial(material, material.VersionTag));
            }
        }

        return ValueTask.FromResult<AccountAuthMaterial?>(null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AccountId>> ListAccountsAsync(
        AgentProviderId provider,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IReadOnlyList<AccountId>>(ct);
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(provider.Value, out Dictionary<string, AccountAuthMaterial>? providerEntries)
                || providerEntries.Count == 0)
            {
                return ValueTask.FromResult<IReadOnlyList<AccountId>>([]);
            }

            List<string> keys = [.. providerEntries.Keys];
            keys.Sort(StringComparer.Ordinal);
            AccountId[] accounts = new AccountId[keys.Count];
            for (int i = 0; i < keys.Count; i++)
            {
                accounts[i] = new AccountId(keys[i]);
            }

            return ValueTask.FromResult<IReadOnlyList<AccountId>>(accounts);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryCommitRefreshedAsync(
        AccountAuthMaterial updated,
        string? expectedVersionTag,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updated);

        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(ct);
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(updated.Provider.Value, out Dictionary<string, AccountAuthMaterial>? providerEntries)
                || !providerEntries.TryGetValue(updated.AccountId.Value, out AccountAuthMaterial? existing)
                || !string.Equals(existing.VersionTag, expectedVersionTag, StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }

            string nextVersion = NextVersionLocked(existing.VersionTag);
            providerEntries[updated.AccountId.Value] = CloneMaterial(updated, nextVersion);
            return ValueTask.FromResult(true);
        }
    }

    private void ObserveVersionTagLocked(string versionTag)
    {
        if (versionTag.Length > 1
            && versionTag[0] == 'v'
            && long.TryParse(versionTag.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out long parsed)
            && parsed > _nextVersion)
        {
            _nextVersion = parsed;
        }
    }

    private string NextVersionLocked(string? avoidTag = null)
    {
        string candidate;
        do
        {
            _nextVersion++;
            candidate = string.Concat("v", _nextVersion.ToString(CultureInfo.InvariantCulture));
        }
        while (avoidTag is not null && string.Equals(candidate, avoidTag, StringComparison.Ordinal));

        return candidate;
    }

    private static AccountAuthMaterial CloneMaterial(AccountAuthMaterial source, string? versionTag)
    {
        IReadOnlyDictionary<string, string>? extraEnvCopy = source.ExtraEnvironment is null
            ? null
            : new Dictionary<string, string>(source.ExtraEnvironment, StringComparer.Ordinal);

        return source with
        {
            SecretBytes = source.SecretBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : source.SecretBytes.ToArray(),
            ExtraEnvironment = extraEnvCopy,
            VersionTag = versionTag,
        };
    }
}
