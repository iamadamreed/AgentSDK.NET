using System.Collections.Frozen;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Validates requested model identifiers against each provider's pinned catalog entries
/// in <see cref="Sha256CliPinStore"/>, rejecting unknown and deprecated models before launching a turn.
/// </summary>
public sealed class CliModelCatalogValidator
{
    private readonly Sha256CliPinStore _pinStore;
    private readonly FrozenDictionary<AgentProviderId, ProviderModelCatalog> _catalogs;

    /// <summary>
    /// Initializes a new instance of the <see cref="CliModelCatalogValidator"/> class.
    /// </summary>
    /// <param name="pinStore">The pin store supplying active and deprecated model catalogs per provider.</param>
    public CliModelCatalogValidator(Sha256CliPinStore pinStore)
    {
        ArgumentNullException.ThrowIfNull(pinStore);
        _pinStore = pinStore;

        Dictionary<AgentProviderId, ProviderModelCatalog> catalogs = new(pinStore.Entries.Count);
        foreach (CliPinEntry entry in pinStore.Entries)
        {
            catalogs[entry.Provider] = BuildCatalog(entry);
        }

        _catalogs = catalogs.ToFrozenDictionary();
    }

    /// <summary>
    /// Validates that <paramref name="modelId"/> is active and not deprecated for <paramref name="provider"/>.
    /// Passing <see langword="null"/> permits the provider's default model.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="modelId">The requested model identifier, or <see langword="null"/> for the provider default.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="modelId"/> is non-null but empty or whitespace.</exception>
    /// <exception cref="AgentStartupException">Thrown when the model is deprecated, unknown, or the provider catalog is missing under strict pinning.</exception>
    public void ValidateModel(AgentProviderId provider, string? modelId)
    {
        if (modelId is null)
        {
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        string trimmed = modelId.Trim();

        if (!_catalogs.TryGetValue(provider, out ProviderModelCatalog? catalog))
        {
            if (_pinStore.StrictPinning)
            {
                throw new AgentStartupException(
                    $"No model catalog pin entry is configured for provider '{provider}'; refusing model '{trimmed}'.");
            }

            return;
        }

        // Deprecated always takes precedence over active (fail closed).
        if (catalog.DeprecatedSet.Contains(trimmed))
        {
            throw new AgentStartupException(
                $"Model '{trimmed}' is deprecated for provider '{provider}' and cannot be used to launch a turn.");
        }

        if (catalog.ActiveSet.Count == 0)
        {
            if (_pinStore.StrictPinning)
            {
                throw new AgentStartupException(
                    $"No active models are pinned in the catalog for provider '{provider}'; refusing model '{trimmed}'.");
            }

            return;
        }

        if (!catalog.ActiveSet.Contains(trimmed))
        {
            throw new AgentStartupException(
                $"Model '{trimmed}' is not in the pinned active model catalog for provider '{provider}'.");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="modelId"/> is present in the provider's active catalog
    /// and is not marked deprecated.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="modelId">The model identifier to check.</param>
    /// <returns><see langword="true"/> if active and not deprecated; otherwise <see langword="false"/>.</returns>
    public bool IsModelActive(AgentProviderId provider, string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || !_catalogs.TryGetValue(provider, out ProviderModelCatalog? catalog))
        {
            return false;
        }

        string trimmed = modelId.Trim();
        return !catalog.DeprecatedSet.Contains(trimmed) && catalog.ActiveSet.Contains(trimmed);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="modelId"/> is marked deprecated for <paramref name="provider"/>.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="modelId">The model identifier to check.</param>
    /// <returns><see langword="true"/> if deprecated; otherwise <see langword="false"/>.</returns>
    public bool IsModelDeprecated(AgentProviderId provider, string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || !_catalogs.TryGetValue(provider, out ProviderModelCatalog? catalog))
        {
            return false;
        }

        return catalog.DeprecatedSet.Contains(modelId.Trim());
    }

    /// <summary>
    /// Gets the pinned active model identifiers for <paramref name="provider"/>.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <returns>The immutable list of active model identifiers, or an empty list if none are configured.</returns>
    public IReadOnlyList<string> GetActiveModels(AgentProviderId provider) =>
        _catalogs.TryGetValue(provider, out ProviderModelCatalog? catalog)
            ? catalog.ActiveList
            : [];

    /// <summary>
    /// Gets the pinned deprecated model identifiers for <paramref name="provider"/>.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <returns>The immutable list of deprecated model identifiers, or an empty list if none are configured.</returns>
    public IReadOnlyList<string> GetDeprecatedModels(AgentProviderId provider) =>
        _catalogs.TryGetValue(provider, out ProviderModelCatalog? catalog)
            ? catalog.DeprecatedList
            : [];

    private static ProviderModelCatalog BuildCatalog(CliPinEntry entry)
    {
        List<string> activeList = NormalizeModels(entry.ActiveModels);
        List<string> deprecatedList = NormalizeModels(entry.DeprecatedModels);

        return new ProviderModelCatalog(
            activeList.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            deprecatedList.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            activeList.AsReadOnly(),
            deprecatedList.AsReadOnly());
    }

    private static List<string> NormalizeModels(IReadOnlyList<string> models)
    {
        List<string> result = new(models.Count);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string model in models)
        {
            if (string.IsNullOrWhiteSpace(model))
            {
                continue;
            }

            string trimmed = model.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private sealed record ProviderModelCatalog(
        FrozenSet<string> ActiveSet,
        FrozenSet<string> DeprecatedSet,
        IReadOnlyList<string> ActiveList,
        IReadOnlyList<string> DeprecatedList);
}
