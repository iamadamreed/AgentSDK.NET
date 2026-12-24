using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Read-only <see cref="IAccountCredentialStore"/> resolving provider account credentials from environment variables.
/// </summary>
/// <remarks>
/// Looks up <c>&lt;PREFIX&gt;_&lt;PROVIDER&gt;_ACCOUNT_&lt;ACCOUNT&gt;_TOKEN</c> (<see cref="AccountAuthKind.StaticOAuthToken"/>)
/// and <c>&lt;PREFIX&gt;_&lt;PROVIDER&gt;_ACCOUNT_&lt;ACCOUNT&gt;_API_KEY</c> (<see cref="AccountAuthKind.ApiKey"/>).
/// </remarks>
public sealed class EnvironmentAccountCredentialStore : IAccountCredentialStore
{
    private const string TokenSuffix = "_TOKEN";
    private const string ApiKeySuffix = "_API_KEY";

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly string _normalizedPrefix;
    private readonly Dictionary<AgentProviderId, AccountId[]>? _knownAccounts;
    private readonly Dictionary<string, string>? _environmentSnapshot;

    /// <summary>
    /// Initializes a new instance of the <see cref="EnvironmentAccountCredentialStore"/> class.
    /// </summary>
    /// <param name="getEnvironmentVariable">Optional delegate resolving a single environment variable by name.</param>
    /// <param name="prefix">Environment variable name prefix (defaults to <c>"AGENTSDK"</c>).</param>
    /// <param name="knownAccounts">Optional explicit mapping of providers to candidate account slots.</param>
    /// <param name="environmentSnapshot">Optional snapshot dictionary used for variable resolution and account discovery.</param>
    public EnvironmentAccountCredentialStore(
        Func<string, string?>? getEnvironmentVariable = null,
        string prefix = "AGENTSDK",
        IReadOnlyDictionary<AgentProviderId, IReadOnlyList<AccountId>>? knownAccounts = null,
        IDictionary<string, string>? environmentSnapshot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        _normalizedPrefix = NormalizeSlug(prefix);
        _environmentSnapshot = environmentSnapshot is null
            ? null
            : new Dictionary<string, string>(environmentSnapshot, StringComparer.Ordinal);
        _getEnvironmentVariable = getEnvironmentVariable
            ?? (_environmentSnapshot is not null
                ? key => _environmentSnapshot.GetValueOrDefault(key)
                : Environment.GetEnvironmentVariable);
        _knownAccounts = CopyKnownAccounts(knownAccounts);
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

        string baseName = BuildBaseKey(provider, accountId);

        string? token = _getEnvironmentVariable(baseName + TokenSuffix);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return ValueTask.FromResult<AccountAuthMaterial?>(new AccountAuthMaterial
            {
                Provider = provider,
                AccountId = accountId,
                Kind = AccountAuthKind.StaticOAuthToken,
                SecretBytes = Encoding.UTF8.GetBytes(token),
                PreferFileDescriptor = true,
            });
        }

        string? apiKey = _getEnvironmentVariable(baseName + ApiKeySuffix);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            return ValueTask.FromResult<AccountAuthMaterial?>(new AccountAuthMaterial
            {
                Provider = provider,
                AccountId = accountId,
                Kind = AccountAuthKind.ApiKey,
                SecretBytes = Encoding.UTF8.GetBytes(apiKey),
                PreferFileDescriptor = true,
            });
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

        List<AccountId> discovered = _knownAccounts is not null
            ? ResolveKnownAccounts(provider)
            : DiscoverFromSnapshot(provider);

        discovered.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        return ValueTask.FromResult<IReadOnlyList<AccountId>>(discovered);
    }

    private List<AccountId> ResolveKnownAccounts(AgentProviderId provider)
    {
        List<AccountId> results = [];
        if (_knownAccounts is null || !_knownAccounts.TryGetValue(provider, out AccountId[]? candidates))
        {
            return results;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (AccountId accountId in candidates)
        {
            if (!seen.Add(accountId.Value))
            {
                continue;
            }

            string baseName = BuildBaseKey(provider, accountId);
            if (!string.IsNullOrWhiteSpace(_getEnvironmentVariable(baseName + TokenSuffix))
                || !string.IsNullOrWhiteSpace(_getEnvironmentVariable(baseName + ApiKeySuffix)))
            {
                results.Add(accountId);
            }
        }

        return results;
    }

    private List<AccountId> DiscoverFromSnapshot(AgentProviderId provider)
    {
        List<AccountId> results = [];
        if (_environmentSnapshot is null || _environmentSnapshot.Count == 0)
        {
            return results;
        }

        string keyPrefix = $"{_normalizedPrefix}_{NormalizeSlug(provider.Value)}_ACCOUNT_";
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (KeyValuePair<string, string> entry in _environmentSnapshot)
        {
            if (string.IsNullOrWhiteSpace(entry.Value)
                || !entry.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string? rawSlug = ExtractAccountSlug(entry.Key, keyPrefix);
            if (string.IsNullOrEmpty(rawSlug) || rawSlug.Length > IdentifierGuard.MaxLength)
            {
                continue;
            }

            string normalized = rawSlug.ToLowerInvariant();
            if (IsValidIdentifier(normalized) && seen.Add(normalized))
            {
                results.Add(new AccountId(normalized));
            }
        }

        return results;
    }

    private string BuildBaseKey(AgentProviderId provider, AccountId accountId)
    {
        return $"{_normalizedPrefix}_{NormalizeSlug(provider.Value)}_ACCOUNT_{NormalizeSlug(accountId.Value)}";
    }

    private static string? ExtractAccountSlug(string envKey, string keyPrefix)
    {
        ReadOnlySpan<char> rest = envKey.AsSpan(keyPrefix.Length);
        if (rest.EndsWith(TokenSuffix, StringComparison.Ordinal))
        {
            return rest[..^TokenSuffix.Length].ToString();
        }

        if (rest.EndsWith(ApiKeySuffix, StringComparison.Ordinal))
        {
            return rest[..^ApiKeySuffix.Length].ToString();
        }

        return null;
    }

    private static Dictionary<AgentProviderId, AccountId[]>? CopyKnownAccounts(
        IReadOnlyDictionary<AgentProviderId, IReadOnlyList<AccountId>>? source)
    {
        if (source is null)
        {
            return null;
        }

        Dictionary<AgentProviderId, AccountId[]> copy = [];
        foreach (KeyValuePair<AgentProviderId, IReadOnlyList<AccountId>> kvp in source)
        {
            copy[kvp.Key] = [.. kvp.Value];
        }

        return copy;
    }

    private static string NormalizeSlug(string value)
    {
        return string.Create(value.Length, value, static (span, input) =>
        {
            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                if (ch is >= 'a' and <= 'z')
                {
                    span[i] = (char)(ch - 32);
                }
                else if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
                {
                    span[i] = ch;
                }
                else
                {
                    span[i] = '_';
                }
            }
        });
    }

    private static bool IsValidIdentifier(string value)
    {
        foreach (char ch in value)
        {
            bool valid = ch is '-' or '_'
                || ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'z'
                || ch is >= 'A' and <= 'Z';
            if (!valid)
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}
