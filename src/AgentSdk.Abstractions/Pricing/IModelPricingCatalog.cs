using AgentSdk.Abstractions.Events;

namespace AgentSdk.Abstractions.Pricing;

/// <summary>
/// Resolves dated token pricing entries and computes token-first USD estimates.
/// </summary>
public interface IModelPricingCatalog
{
    /// <summary>
    /// Resolves the most specific pricing entry effective on or before <paramref name="asOfUtc"/>.
    /// </summary>
    /// <param name="model">Provider model identifier.</param>
    /// <param name="asOfUtc">Observation timestamp.</param>
    /// <returns>The matched <see cref="ModelPriceEntry"/>, or <see langword="null"/> if unknown.</returns>
    ModelPriceEntry? TryGetPrice(string model, DateTimeOffset asOfUtc);

    /// <summary>
    /// Computes an estimated USD cost from a <see cref="UsageObservedEvent"/>'s token and cache fields.
    /// </summary>
    /// <param name="usage">Observed token usage event.</param>
    /// <returns>Estimated USD cost, or <see langword="null"/> when the model is not in the catalog.</returns>
    decimal? EstimateCostUsd(UsageObservedEvent usage);
}
