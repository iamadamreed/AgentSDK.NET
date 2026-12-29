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

    public static bool TryExtractUsageSinceLastResult(
        JsonElement root,
        string fallbackModel,
        out (ulong Input, ulong Output, ulong CacheRead, ulong CacheWrite5m, ulong CacheWrite1h, decimal? CostUsd, string Model, ulong ContextWindowTokens) result)
    {
        result = default;
        if (!root.TryGetProperty("model_usage_since_last_result"u8, out JsonElement modelUsage)
            || modelUsage.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        ulong input = 0, output = 0, cacheRead = 0, cacheWrite5m = 0, cacheWrite1h = 0;
        decimal cost = 0m;
        bool hasCost = false;
        int entryCount = 0;
        string? firstModel = null;
        ulong firstContextWindow = 0;
        bool hasFallbackMatch = false;
        ulong matchedContextWindow = 0;
        bool canMatchFallback = !string.IsNullOrWhiteSpace(fallbackModel)
            && !string.Equals(fallbackModel, "unknown", StringComparison.Ordinal);

        foreach (JsonProperty entry in modelUsage.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            entryCount++;
            ulong entryContext = AccumulateModelUsageEntry(entry.Value, ref input, ref output, ref cacheRead, ref cacheWrite5m, ref cacheWrite1h, ref cost, ref hasCost);
            if (firstModel is null && !string.IsNullOrWhiteSpace(entry.Name))
            {
                firstModel = entry.Name;
                firstContextWindow = entryContext;
            }

            if (canMatchFallback && string.Equals(entry.Name, fallbackModel, StringComparison.Ordinal))
            {
                hasFallbackMatch = true;
                matchedContextWindow = entryContext;
            }
        }

        string selectedModel = hasFallbackMatch ? fallbackModel : (firstModel ?? fallbackModel);
        ulong contextWindow = hasFallbackMatch ? matchedContextWindow : firstContextWindow;
        if (contextWindow == 0)
        {
            (_, contextWindow) = ExtractModelUsage(root, selectedModel);
        }

        decimal? costUsd = entryCount == 0 ? 0m : (hasCost ? cost : null);
        result = (input, output, cacheRead, cacheWrite5m, cacheWrite1h, costUsd, selectedModel, contextWindow);
        return true;
    }

    private static ulong AccumulateModelUsageEntry(
        JsonElement entry,
        ref ulong input,
        ref ulong output,
        ref ulong cacheRead,
        ref ulong cacheWrite5m,
        ref ulong cacheWrite1h,
        ref decimal cost,
        ref bool hasCost)
    {
        input += GetOptionalUInt64(entry, "inputTokens"u8) ?? 0;
        output += GetOptionalUInt64(entry, "outputTokens"u8) ?? 0;
        cacheRead += GetOptionalUInt64(entry, "cacheReadInputTokens"u8) ?? 0;

        ulong write5m = GetOptionalUInt64(entry, "cacheCreationEphemeral5mInputTokens"u8) ?? 0;
        ulong write1h = GetOptionalUInt64(entry, "cacheCreationEphemeral1hInputTokens"u8) ?? 0;
        ulong writeTotal = GetOptionalUInt64(entry, "cacheCreationInputTokens"u8) ?? 0;
        if (write5m == 0 && write1h == 0 && writeTotal > 0)
        {
            write5m = writeTotal;
        }

        cacheWrite5m += write5m;
        cacheWrite1h += write1h;

        if (GetOptionalDecimal(entry, "costUSD"u8) is { } entryCost)
        {
            cost += entryCost;
            hasCost = true;
        }

        return GetOptionalUInt64(entry, "contextWindow"u8) ?? 0;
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
