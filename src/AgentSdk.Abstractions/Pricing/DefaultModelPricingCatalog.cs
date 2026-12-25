using AgentSdk.Abstractions.Events;

namespace AgentSdk.Abstractions.Pricing;

/// <summary>
/// Thread-safe default dated pricing catalog covering Claude, Gemini, and Grok model families.
/// </summary>
public sealed class DefaultModelPricingCatalog : IModelPricingCatalog
{
    private const decimal TokensPerMillion = 1_000_000m;

    private static readonly IReadOnlyList<ModelPriceEntry> s_defaultEntries =
    [
        new("claude-opus", new DateOnly(2026, 1, 1), 15.00m, 75.00m, 1.50m, 18.75m, 30.00m),
        new("claude-sonnet", new DateOnly(2026, 1, 1), 3.00m, 15.00m, 0.30m, 3.75m, 6.00m),
        new("claude-haiku", new DateOnly(2026, 1, 1), 1.00m, 5.00m, 0.10m, 1.25m, 2.00m),
        new("opus", new DateOnly(2026, 1, 1), 15.00m, 75.00m, 1.50m, 18.75m, 30.00m),
        new("sonnet", new DateOnly(2026, 1, 1), 3.00m, 15.00m, 0.30m, 3.75m, 6.00m),
        new("haiku", new DateOnly(2026, 1, 1), 1.00m, 5.00m, 0.10m, 1.25m, 2.00m),
        new("gemini-4-carbon", new DateOnly(2026, 1, 1), 2.50m, 15.00m, 0.25m, 2.50m, 2.50m),
        new("gemini-4-neon", new DateOnly(2026, 1, 1), 1.25m, 10.00m, 0.125m, 1.25m, 1.25m),
        new("gemini-4-hydrogen", new DateOnly(2026, 1, 1), 0.30m, 2.50m, 0.03m, 0.30m, 0.30m),
        new("gemini-helium", new DateOnly(2026, 1, 1), 0.10m, 0.40m, 0.01m, 0.10m, 0.10m),
        new("grok-4.7-build-fast", new DateOnly(2026, 1, 1), 6.00m, 30.00m, 0.60m, 6.00m, 6.00m),
        new("grok-4.7", new DateOnly(2026, 1, 1), 3.00m, 15.00m, 0.30m, 3.00m, 3.00m),
        new("grok-4.6", new DateOnly(2026, 1, 1), 2.00m, 10.00m, 0.20m, 2.00m, 2.00m),
        new("grok-4.5", new DateOnly(2026, 1, 1), 0.50m, 2.00m, 0.05m, 0.50m, 0.50m),
    ];

    private readonly ModelPriceEntry[] _entries;

    /// <summary>Gets the shared default instance with built-in dated entries.</summary>
    public static DefaultModelPricingCatalog Instance { get; } = new(s_defaultEntries);

    /// <summary>
    /// Initializes a new <see cref="DefaultModelPricingCatalog"/> using the supplied entries.
    /// </summary>
    /// <param name="entries">Pricing entries to match against.</param>
    public DefaultModelPricingCatalog(IEnumerable<ModelPriceEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries =
        [
            .. entries
                .OrderByDescending(static e => e.ModelPrefix.Length)
                .ThenByDescending(static e => e.EffectiveDate),
        ];
    }

    /// <inheritdoc />
    public ModelPriceEntry? TryGetPrice(string model, DateTimeOffset asOfUtc)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        DateOnly targetDate = DateOnly.FromDateTime(asOfUtc.UtcDateTime);
        ModelPriceEntry? best = null;
        foreach (ModelPriceEntry entry in _entries)
        {
            if (entry.EffectiveDate > targetDate)
            {
                continue;
            }

            if (!model.StartsWith(entry.ModelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (best is null
                || entry.ModelPrefix.Length > best.ModelPrefix.Length
                || (entry.ModelPrefix.Length == best.ModelPrefix.Length && entry.EffectiveDate > best.EffectiveDate))
            {
                best = entry;
            }
        }

        return best;
    }

    /// <inheritdoc />
    public decimal? EstimateCostUsd(UsageObservedEvent usage)
    {
        ArgumentNullException.ThrowIfNull(usage);

        ModelPriceEntry? price = TryGetPrice(usage.Model, usage.SourceTimestampUtc == default ? usage.PublishedAtUtc : usage.SourceTimestampUtc);
        if (price is null)
        {
            return null;
        }

        decimal cost =
            (usage.InputTokens * price.InputUsdPerMillion) +
            (usage.OutputTokens * price.OutputUsdPerMillion) +
            (usage.CacheReadTokens * price.CacheReadUsdPerMillion) +
            (usage.CacheWrite5mTokens * price.CacheWrite5mUsdPerMillion) +
            (usage.CacheWrite1hTokens * price.CacheWrite1hUsdPerMillion);

        return cost / TokensPerMillion;
    }
}
