using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Acp;

internal static class AcpProtocolCodec
{
    private const int ProtocolVersion = 1;
    private const string ClientName = "AgentSDK.NET";
    private const string ClientVersion = "0.1.0";
    internal const int AuthOrQuotaErrorCode = -32000;

    private static readonly SearchValues<string> s_quotaErrorTerms = SearchValues.Create(
        [
            "quota",
            "rate limit",
            "rate_limit",
            "429",
            "limit exceeded",
            "resource exhausted",
            "resource_exhausted",
        ],
        StringComparison.OrdinalIgnoreCase);

    public static void WriteInitializeParams(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("protocolVersion"u8, ProtocolVersion);
        writer.WritePropertyName("clientCapabilities"u8);
        writer.WriteStartObject();
        writer.WriteEndObject();
        writer.WritePropertyName("clientInfo"u8);
        writer.WriteStartObject();
        writer.WriteString("name"u8, ClientName);
        writer.WriteString("version"u8, ClientVersion);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    public static void WriteSetConfigOptionParams(
        Utf8JsonWriter writer,
        string sessionId,
        string configId,
        string value)
    {
        writer.WriteStartObject();
        writer.WriteString("sessionId"u8, sessionId);
        writer.WriteString("configId"u8, configId);
        writer.WriteString("value"u8, value);
        writer.WriteEndObject();
    }

    public static void WriteSessionIdObject(Utf8JsonWriter writer, string sessionId)
    {
        writer.WriteStartObject();
        writer.WriteString("sessionId"u8, sessionId);
        writer.WriteEndObject();
    }

    public static void WriteSortedMcpServers(Utf8JsonWriter writer, IReadOnlyList<McpServerConfig> servers)
    {
        writer.WriteStartArray();
        if (servers.Count > 0)
        {
            McpServerConfig[] sorted = [.. servers.OrderBy(static s => s.Name, StringComparer.Ordinal)];
            foreach (McpServerConfig server in sorted)
            {
                writer.WriteStartObject();
                switch (server.Transport)
                {
                    case McpTransportKind.StreamableHttp:
                        writer.WriteString("type"u8, "http"u8);
                        writer.WriteString("name"u8, server.Name);
                        writer.WriteString("url"u8, server.Endpoint?.ToString() ?? string.Empty);
                        writer.WritePropertyName("headers"u8);
                        WriteSortedKeyValuePairs(writer, server.Headers);
                        break;
                    case McpTransportKind.LegacySse:
                        writer.WriteString("type"u8, "sse"u8);
                        writer.WriteString("name"u8, server.Name);
                        writer.WriteString("url"u8, server.Endpoint?.ToString() ?? string.Empty);
                        writer.WritePropertyName("headers"u8);
                        WriteSortedKeyValuePairs(writer, server.Headers);
                        break;
                    case McpTransportKind.Stdio:
                        writer.WriteString("name"u8, server.Name);
                        writer.WriteString("command"u8, server.Command ?? string.Empty);
                        writer.WritePropertyName("args"u8);
                        writer.WriteStartArray();
                        foreach (string arg in server.Args)
                        {
                            writer.WriteStringValue(arg);
                        }

                        writer.WriteEndArray();
                        writer.WritePropertyName("env"u8);
                        WriteSortedKeyValuePairs(writer, server.Env);
                        break;
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    public static void WriteSortedKeyValuePairs(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> pairs)
    {
        writer.WriteStartArray();
        foreach (KeyValuePair<string, string> kvp in pairs.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("name"u8, kvp.Key);
            writer.WriteString("value"u8, kvp.Value);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    public static void WritePromptParams(Utf8JsonWriter writer, string sessionId, PromptInput prompt)
    {
        writer.WriteStartObject();
        writer.WriteString("sessionId"u8, sessionId);
        writer.WritePropertyName("prompt"u8);
        writer.WriteStartArray();
        foreach (PromptContentBlock block in prompt.Blocks)
        {
            writer.WriteStartObject();
            switch (block)
            {
                case TextContentBlock text:
                    writer.WriteString("type"u8, "text"u8);
                    writer.WriteString("text"u8, text.Text);
                    break;
                case ImageContentBlock image:
                    writer.WriteString("type"u8, "image"u8);
                    writer.WriteString("mimeType"u8, image.MediaType);
                    writer.WriteString("data"u8, image.Base64Data);
                    break;
                case AudioContentBlock audio:
                    writer.WriteString("type"u8, "audio"u8);
                    writer.WriteString("mimeType"u8, audio.MediaType);
                    writer.WriteString("data"u8, audio.Base64Data);
                    break;
                case EmbeddedContextBlock embedded:
                    writer.WriteString("type"u8, "resource"u8);
                    writer.WritePropertyName("resource"u8);
                    writer.WriteStartObject();
                    writer.WriteString("uri"u8, embedded.Uri);
                    writer.WriteString("mimeType"u8, embedded.MediaType);
                    writer.WriteString("text"u8, embedded.Text);
                    writer.WriteEndObject();
                    break;
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public static ReadOnlyMemory<byte> BuildPermissionOutcomePayload(string optionId)
    {
        using PooledBufferWriter buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("outcome"u8);
            writer.WriteStartObject();
            writer.WriteString("outcome"u8, "selected"u8);
            writer.WriteString("optionId"u8, optionId);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static (AgentCapabilities Capabilities, bool SupportsSessionClose) NegotiateCapabilities(
        JsonElement initializeResult,
        AgentCapabilities staticCapabilities,
        bool currentSupportsSessionClose)
    {
        if (initializeResult.ValueKind != JsonValueKind.Object
            || !initializeResult.TryGetProperty("agentCapabilities"u8, out JsonElement agentCaps)
            || agentCaps.ValueKind != JsonValueKind.Object)
        {
            return (staticCapabilities, currentSupportsSessionClose);
        }

        bool supportsImages = staticCapabilities.SupportsImages;
        bool supportsAudio = staticCapabilities.SupportsAudio;
        if (TryGetObject(agentCaps, "promptCapabilities"u8, "prompt_capabilities"u8, out JsonElement promptCaps))
        {
            supportsImages = GetOptionalBool(promptCaps, "image"u8) ?? supportsImages;
            supportsAudio = GetOptionalBool(promptCaps, "audio"u8) ?? supportsAudio;
        }

        bool supportsHttpMcp = staticCapabilities.SupportsHttpMcp;
        if (TryGetObject(agentCaps, "mcpCapabilities"u8, "mcp_capabilities"u8, out JsonElement mcpCaps))
        {
            supportsHttpMcp = GetOptionalBool(mcpCaps, "http"u8) ?? supportsHttpMcp;
        }

        bool? loadSession = GetOptionalBool(agentCaps, "loadSession"u8) ?? GetOptionalBool(agentCaps, "load_session"u8);
        bool supportsResume = staticCapabilities.SupportsResume;
        bool supportsFork = staticCapabilities.SupportsFork;
        bool supportsSessionClose = currentSupportsSessionClose;

        if (TryGetObject(agentCaps, "sessionCapabilities"u8, "session_capabilities"u8, out JsonElement sessionCaps))
        {
            supportsResume = HasProperty(sessionCaps, "resume"u8)
                || HasProperty(sessionCaps, "load"u8)
                || (loadSession ?? false);
            supportsFork = HasProperty(sessionCaps, "fork"u8);
            supportsSessionClose = HasProperty(sessionCaps, "close"u8);
        }
        else if (loadSession.HasValue)
        {
            supportsResume = loadSession.Value;
        }

        AgentCapabilities negotiated = staticCapabilities with
        {
            SupportsResume = supportsResume,
            SupportsFork = supportsFork,
            SupportsImages = supportsImages,
            SupportsAudio = supportsAudio,
            SupportsHttpMcp = supportsHttpMcp,
        };
        return (negotiated, supportsSessionClose);
    }

    public static string? ExtractAgentVersion(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (result.TryGetProperty("agentInfo"u8, out JsonElement agentInfo)
            && agentInfo.ValueKind == JsonValueKind.Object)
        {
            string? version = GetString(agentInfo, "version"u8);
            if (!string.IsNullOrWhiteSpace(version))
            {
                return version;
            }
        }

        if (result.TryGetProperty("_meta"u8, out JsonElement meta)
            && meta.ValueKind == JsonValueKind.Object)
        {
            string? version = GetString(meta, "agentVersion"u8);
            if (!string.IsNullOrWhiteSpace(version))
            {
                return version;
            }
        }

        return null;
    }

    public static string? ExtractChunkText(JsonElement update)
    {
        if (update.TryGetProperty("content"u8, out JsonElement content) && content.ValueKind == JsonValueKind.Object)
        {
            string? text = GetString(content, "text"u8);
            if (text is not null)
            {
                return text;
            }
        }

        return GetString(update, "text"u8);
    }

    public static string? ExtractToolOutputText(JsonElement update)
    {
        if (update.TryGetProperty("rawOutput"u8, out JsonElement rawOutput))
        {
            return rawOutput.ValueKind == JsonValueKind.String
                ? rawOutput.GetString()
                : rawOutput.GetRawText();
        }

        if (update.TryGetProperty("content"u8, out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            StringBuilder sb = new();
            foreach (JsonElement item in content.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? text = ExtractChunkText(item);
                if (!string.IsNullOrEmpty(text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return null;
    }

    public static string ExtractPermissionInputJson(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("toolCall"u8, out JsonElement toolCall)
            && toolCall.ValueKind == JsonValueKind.Object
            && toolCall.TryGetProperty("rawInput"u8, out JsonElement rawInput))
        {
            return rawInput.GetRawText();
        }

        return "{}";
    }

    public static string SelectPermissionOptionId(JsonElement parameters, string targetKind)
    {
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("options"u8, out JsonElement options)
            && options.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement option in options.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? kind = GetString(option, "kind"u8);
                string? optionId = GetString(option, "optionId"u8);
                if (!string.IsNullOrWhiteSpace(optionId)
                    && (string.Equals(kind, targetKind, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(optionId, targetKind, StringComparison.OrdinalIgnoreCase)))
                {
                    return optionId;
                }
            }
        }

        return targetKind;
    }

    public static decimal? ExtractCostUsd(JsonElement usage)
    {
        if (usage.TryGetProperty("cost"u8, out JsonElement costElement)
            && costElement.ValueKind == JsonValueKind.Object
            && costElement.TryGetProperty("amount"u8, out JsonElement amountElement)
            && amountElement.TryGetDecimal(out decimal parsedAmount))
        {
            return parsedAmount;
        }

        if (usage.TryGetProperty("costUsdTicks"u8, out JsonElement ticksElement)
            && ticksElement.ValueKind == JsonValueKind.Number
            && ticksElement.TryGetDecimal(out decimal ticks))
        {
            // Verified on grok 1.0.116 (17-sessions.md:342): 10^10 ticks per USD.
            return ticks / 10_000_000_000m;
        }

        if (usage.TryGetProperty("estimatedCostUsd"u8, out JsonElement directCost)
            && directCost.TryGetDecimal(out decimal parsedDirect))
        {
            return parsedDirect;
        }

        return usage.TryGetProperty("estimated_cost_usd"u8, out JsonElement snakeCost)
            && snakeCost.TryGetDecimal(out decimal parsedSnake)
            ? parsedSnake
            : null;
    }

    public static bool IsQuotaError(JsonRpcError error) =>
        error.Code == AuthOrQuotaErrorCode && error.Message.AsSpan().ContainsAny(s_quotaErrorTerms);

    public static bool TryGetObject(
        JsonElement parent,
        ReadOnlySpan<byte> camelCase,
        ReadOnlySpan<byte> snakeCase,
        out JsonElement obj)
    {
        if (parent.TryGetProperty(camelCase, out obj) && obj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (parent.TryGetProperty(snakeCase, out obj) && obj.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        obj = default;
        return false;
    }

    public static bool HasProperty(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.False;

    public static bool? GetOptionalBool(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    public static ulong? GetOptionalUInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetUInt64(out ulong parsed)
            ? parsed
            : null;

    public static int? GetOptionalInt32(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out int parsed)
            ? parsed
            : null;

    public static long? GetOptionalInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out long parsed)
            ? parsed
            : null;

    public static string? GetString(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static string FormatPermissionId(long counter) =>
        string.Create(CultureInfo.InvariantCulture, $"perm-{counter}");
}
