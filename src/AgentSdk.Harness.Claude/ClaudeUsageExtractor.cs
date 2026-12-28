using System.Text.Json;

namespace AgentSdk.Harness.Claude;

internal static class ClaudeUsageExtractor
{
    public static (ulong Input, ulong Output, ulong CacheRead, ulong CacheWrite5m, ulong CacheWrite1h) ExtractUsageTokens(JsonElement root)
    {
        if (!root.TryGetProperty("usage"u8, out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return (0, 0, 0, 0, 0);
        }

        ulong inputTokens = GetOptionalUInt64(usage, "input_tokens"u8) ?? 0;
        ulong outputTokens = GetOptionalUInt64(usage, "output_tokens"u8) ?? 0;
        ulong cacheReadTokens = GetOptionalUInt64(usage, "cache_read_input_tokens"u8) ?? 0;
        ulong cacheCreationTotal = GetOptionalUInt64(usage, "cache_creation_input_tokens"u8) ?? 0;
        ulong cacheWrite5mTokens = 0;
        ulong cacheWrite1hTokens = 0;

        if (usage.TryGetProperty("cache_creation"u8, out JsonElement cacheCreation)
            && cacheCreation.ValueKind == JsonValueKind.Object)
        {
            cacheWrite5mTokens = GetOptionalUInt64(cacheCreation, "ephemeral_5m_input_tokens"u8) ?? 0;
            cacheWrite1hTokens = GetOptionalUInt64(cacheCreation, "ephemeral_1h_input_tokens"u8) ?? 0;
        }

        if (cacheWrite5mTokens == 0 && cacheWrite1hTokens == 0 && cacheCreationTotal > 0)
        {
            cacheWrite5mTokens = cacheCreationTotal;
        }

        return (inputTokens, outputTokens, cacheReadTokens, cacheWrite5mTokens, cacheWrite1hTokens);
    }

    public static (string Model, ulong ContextWindowTokens) ExtractModelUsage(JsonElement root, string fallbackModel)
    {
        string model = fallbackModel;
        ulong contextWindowTokens = 0;

        if (!root.TryGetProperty("modelUsage"u8, out JsonElement modelUsage)
            || modelUsage.ValueKind != JsonValueKind.Object)
        {
            return (model, contextWindowTokens);
        }

        if (!string.IsNullOrWhiteSpace(fallbackModel)
            && !string.Equals(fallbackModel, "unknown", StringComparison.Ordinal))
        {
            if (modelUsage.TryGetProperty(fallbackModel, out JsonElement matched)
                && matched.ValueKind == JsonValueKind.Object)
            {
                contextWindowTokens = GetOptionalUInt64(matched, "contextWindow"u8) ?? 0;
            }

            return (fallbackModel, contextWindowTokens);
        }

        foreach (JsonProperty entry in modelUsage.EnumerateObject())
        {
            if (!string.IsNullOrWhiteSpace(entry.Name))
            {
                model = entry.Name;
            }

            if (entry.Value.ValueKind == JsonValueKind.Object)
            {
                contextWindowTokens = GetOptionalUInt64(entry.Value, "contextWindow"u8) ?? 0;
            }

            break;
        }

        return (model, contextWindowTokens);
    }

    public static decimal? GetOptionalDecimal(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetDecimal(out decimal value)
            ? value
            : null;

    private static ulong? GetOptionalUInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetUInt64(out ulong value)
            ? value
            : null;
}
