namespace AgentSdk.Abstractions.Pricing;

/// <summary>
/// Per-million-token pricing entry for a model version effective on a specific date.
/// </summary>
/// <param name="ModelPrefix">Model identifier or prefix matched ordinally (case-insensitive).</param>
/// <param name="EffectiveDate">Date when this pricing entry became effective.</param>
/// <param name="InputUsdPerMillion">USD cost per 1M uncached input tokens.</param>
/// <param name="OutputUsdPerMillion">USD cost per 1M output tokens.</param>
/// <param name="CacheReadUsdPerMillion">USD cost per 1M prompt-cache read tokens.</param>
/// <param name="CacheWrite5mUsdPerMillion">USD cost per 1M 5-minute prompt-cache write tokens.</param>
/// <param name="CacheWrite1hUsdPerMillion">USD cost per 1M 1-hour prompt-cache write tokens.</param>
public sealed record ModelPriceEntry(
    string ModelPrefix,
    DateOnly EffectiveDate,
    decimal InputUsdPerMillion,
    decimal OutputUsdPerMillion,
    decimal CacheReadUsdPerMillion,
    decimal CacheWrite5mUsdPerMillion,
    decimal CacheWrite1hUsdPerMillion);
