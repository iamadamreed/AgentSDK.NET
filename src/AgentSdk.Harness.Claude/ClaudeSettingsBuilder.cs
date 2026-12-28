using System.Text;
using System.Text.Json;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Harness.Claude;

/// <summary>
/// AOT-safe builder and merger for Claude Code <c>settings.json</c> payloads.
/// </summary>
public static class ClaudeSettingsBuilder
{
    /// <summary>Maximum UTF-8 byte length accepted by Claude Code for <c>--settings</c> files (2 MiB).</summary>
    internal const int MaxSettingsJsonBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Serializes a <see cref="ClaudeSettingsSpec"/> into a valid UTF-8 JSON object string.
    /// </summary>
    /// <param name="spec">Typed Claude settings specification.</param>
    /// <returns>Valid JSON object string suitable for Claude <c>--settings</c>.</returns>
    public static string BuildJson(ClaudeSettingsSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSpec(spec);

        string typedJson = WriteTypedSettingsJson(spec);
        if (spec.AdditionalPropertiesJson is null)
        {
            ValidateSettingsSize(typedJson, nameof(spec));
            return typedJson;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(spec.AdditionalPropertiesJson, nameof(spec));
        return MergeJson(typedJson, spec.AdditionalPropertiesJson);
    }

    /// <summary>
    /// Merges two Claude <c>settings.json</c> JSON objects, concatenating <c>hooks</c> rule arrays per event key
    /// and recursively merging nested objects while letting override scalar values win.
    /// </summary>
    /// <param name="baseJson">Base JSON object string.</param>
    /// <param name="overrideJson">Override JSON object string.</param>
    /// <returns>Merged valid JSON object string.</returns>
    public static string MergeJson(string baseJson, string overrideJson)
    {
        using JsonDocument baseDoc = ParseJsonObject(baseJson, nameof(baseJson));
        using JsonDocument overrideDoc = ParseJsonObject(overrideJson, nameof(overrideJson));

        using PooledBufferWriter buffer = new(512);
        using (Utf8JsonWriter writer = new(buffer))
        {
            WriteMergedObject(writer, baseDoc.RootElement, overrideDoc.RootElement, isRoot: true);
            writer.Flush();
        }

        if (buffer.WrittenSpan.Length > MaxSettingsJsonBytes)
        {
            throw new ArgumentException($"Merged settings JSON exceeds Claude Code's {MaxSettingsJsonBytes}-byte limit.", nameof(overrideJson));
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string ValidateAndNormalizeObjectJson(string json, string paramName)
    {
        ValidateSettingsSize(json, paramName);
        using JsonDocument doc = ParseJsonObject(json, paramName);
        string normalized = doc.RootElement.GetRawText();
        ValidateSettingsSize(normalized, paramName);
        return normalized;
    }

    private static void ValidateSettingsSize(string json, string paramName)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxSettingsJsonBytes)
        {
            throw new ArgumentException($"Settings JSON for '{paramName}' exceeds Claude Code's {MaxSettingsJsonBytes}-byte limit.", paramName);
        }
    }

    private static void ValidateSpec(ClaudeSettingsSpec spec)
    {
        if (spec.CleanupPeriodDays.HasValue)
        {
            // Claude Code settings-reference.md requires cleanupPeriodDays >= 1; 0 invalidates the entire settings file.
            ArgumentOutOfRangeException.ThrowIfLessThan(spec.CleanupPeriodDays.Value, 1, nameof(spec));
        }

        if (spec.CrossSessionInbound is not null
            && spec.CrossSessionInbound is not ("accept" or "hold" or "refuse"))
        {
            throw new ArgumentException(
                $"CrossSessionInbound must be 'accept', 'hold', or 'refuse', got '{spec.CrossSessionInbound}'.",
                nameof(spec));
        }

        foreach (KeyValuePair<string, IReadOnlyList<ClaudeHookRule>> entry in spec.Hooks)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Key, nameof(spec));
            ArgumentNullException.ThrowIfNull(entry.Value, nameof(spec));
            ValidateHookRules(entry.Value);
        }
    }

    private static void ValidateHookRules(IReadOnlyList<ClaudeHookRule> rules)
    {
        foreach (ClaudeHookRule rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule, nameof(rules));
            ArgumentNullException.ThrowIfNull(rule.Hooks, nameof(rules));
            foreach (ClaudeHookCommand hook in rule.Hooks)
            {
                ArgumentNullException.ThrowIfNull(hook, nameof(rules));
                ValidateHookCommand(hook);
            }
        }
    }

    private static void ValidateHookCommand(ClaudeHookCommand hook)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hook.Command, nameof(hook));
        if (hook.Command.Contains('\r', StringComparison.Ordinal)
            || hook.Command.Contains('\n', StringComparison.Ordinal)
            || hook.Command.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Hook command must not contain CR, LF, or NUL characters.", nameof(hook));
        }

        if (hook.TimeoutSeconds.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(hook.TimeoutSeconds.Value, 0, nameof(hook));
        }

        if (hook.OnFailure is not null
            && (string.IsNullOrWhiteSpace(hook.OnFailure)
                || hook.OnFailure.Contains('\r', StringComparison.Ordinal)
                || hook.OnFailure.Contains('\n', StringComparison.Ordinal)
                || hook.OnFailure.Contains('\0', StringComparison.Ordinal)))
        {
            throw new ArgumentException("Hook OnFailure policy must be non-empty and must not contain CR, LF, or NUL characters.", nameof(hook));
        }
    }

    private static string WriteTypedSettingsJson(ClaudeSettingsSpec spec)
    {
        using PooledBufferWriter buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            WriteHooksSection(writer, spec.Hooks);
            WritePermissionsSection(writer, spec.Permissions);

            if (spec.DisableSkillShellExecution.HasValue)
            {
                writer.WriteBoolean("disableSkillShellExecution"u8, spec.DisableSkillShellExecution.Value);
            }

            if (spec.CleanupPeriodDays.HasValue)
            {
                writer.WriteNumber("cleanupPeriodDays"u8, spec.CleanupPeriodDays.Value);
            }

            if (spec.CrossSessionInbound is not null)
            {
                writer.WriteString("crossSessionInbound"u8, spec.CrossSessionInbound);
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteHooksSection(
        Utf8JsonWriter writer,
        IReadOnlyDictionary<string, IReadOnlyList<ClaudeHookRule>> hooks)
    {
        bool wroteHeader = false;
        foreach (KeyValuePair<string, IReadOnlyList<ClaudeHookRule>> entry in hooks.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (entry.Value.Count == 0)
            {
                continue;
            }

            if (!wroteHeader)
            {
                writer.WritePropertyName("hooks"u8);
                writer.WriteStartObject();
                wroteHeader = true;
            }

            writer.WritePropertyName(entry.Key);
            writer.WriteStartArray();
            foreach (ClaudeHookRule rule in entry.Value)
            {
                WriteHookRule(writer, rule);
            }

            writer.WriteEndArray();
        }

        if (wroteHeader)
        {
            writer.WriteEndObject();
        }
    }

    private static void WriteHookRule(Utf8JsonWriter writer, ClaudeHookRule rule)
    {
        writer.WriteStartObject();
        if (!string.IsNullOrWhiteSpace(rule.Matcher))
        {
            writer.WriteString("matcher"u8, rule.Matcher);
        }

        writer.WritePropertyName("hooks"u8);
        writer.WriteStartArray();
        foreach (ClaudeHookCommand command in rule.Hooks)
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "command"u8);
            writer.WriteString("command"u8, command.Command);
            if (command.TimeoutSeconds.HasValue)
            {
                writer.WriteNumber("timeout"u8, command.TimeoutSeconds.Value);
            }

            if (!string.IsNullOrWhiteSpace(command.OnFailure))
            {
                writer.WriteString("onFailure"u8, command.OnFailure);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WritePermissionsSection(Utf8JsonWriter writer, ClaudePermissionsSettings? permissions)
    {
        if (permissions is null
            || (permissions.BlockWritesOutsideWorkingDirectories is null
                && permissions.Allow is null
                && permissions.Deny is null))
        {
            return;
        }

        writer.WritePropertyName("permissions"u8);
        writer.WriteStartObject();
        if (permissions.BlockWritesOutsideWorkingDirectories.HasValue)
        {
            writer.WriteBoolean("blockWritesOutsideWorkingDirectories"u8, permissions.BlockWritesOutsideWorkingDirectories.Value);
        }

        WriteStringArrayIfNotNull(writer, "allow"u8, permissions.Allow);
        WriteStringArrayIfNotNull(writer, "deny"u8, permissions.Deny);
        writer.WriteEndObject();
    }

    private static void WriteStringArrayIfNotNull(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static JsonDocument ParseJsonObject(string json, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json, paramName);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Settings JSON for '{paramName}' is not valid JSON.", paramName, ex);
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new ArgumentException($"Settings JSON for '{paramName}' must be a JSON object.", paramName);
        }

        return doc;
    }

    private static void WriteMergedObject(Utf8JsonWriter writer, JsonElement baseObj, JsonElement overrideObj, bool isRoot)
    {
        Dictionary<string, JsonElement> overrideProps = new(StringComparer.Ordinal);
        foreach (JsonProperty prop in overrideObj.EnumerateObject())
        {
            overrideProps[prop.Name] = prop.Value;
        }

        writer.WriteStartObject();
        HashSet<string> written = new(StringComparer.Ordinal);
        foreach (JsonProperty baseProp in baseObj.EnumerateObject())
        {
            written.Add(baseProp.Name);
            writer.WritePropertyName(baseProp.Name);

            if (!overrideProps.TryGetValue(baseProp.Name, out JsonElement overrideVal))
            {
                baseProp.Value.WriteTo(writer);
                continue;
            }

            WriteMergedPropertyValue(writer, baseProp.Name, baseProp.Value, overrideVal, isRoot);
        }

        foreach (JsonProperty prop in overrideObj.EnumerateObject())
        {
            if (written.Add(prop.Name))
            {
                writer.WritePropertyName(prop.Name);
                prop.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteMergedPropertyValue(
        Utf8JsonWriter writer,
        string propertyName,
        JsonElement baseVal,
        JsonElement overrideVal,
        bool isRoot)
    {
        if (isRoot
            && string.Equals(propertyName, "hooks", StringComparison.Ordinal)
            && baseVal.ValueKind == JsonValueKind.Object
            && overrideVal.ValueKind == JsonValueKind.Object)
        {
            WriteMergedHooksObject(writer, baseVal, overrideVal);
            return;
        }

        if (baseVal.ValueKind == JsonValueKind.Object && overrideVal.ValueKind == JsonValueKind.Object)
        {
            WriteMergedObject(writer, baseVal, overrideVal, isRoot: false);
            return;
        }

        overrideVal.WriteTo(writer);
    }

    private static void WriteMergedHooksObject(Utf8JsonWriter writer, JsonElement baseHooks, JsonElement overrideHooks)
    {
        Dictionary<string, JsonElement> overrideEvents = new(StringComparer.Ordinal);
        foreach (JsonProperty prop in overrideHooks.EnumerateObject())
        {
            overrideEvents[prop.Name] = prop.Value;
        }

        writer.WriteStartObject();
        HashSet<string> written = new(StringComparer.Ordinal);
        foreach (JsonProperty baseEvent in baseHooks.EnumerateObject())
        {
            written.Add(baseEvent.Name);
            writer.WritePropertyName(baseEvent.Name);

            if (!overrideEvents.TryGetValue(baseEvent.Name, out JsonElement overrideRules))
            {
                baseEvent.Value.WriteTo(writer);
            }
            else if (baseEvent.Value.ValueKind == JsonValueKind.Array && overrideRules.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (JsonElement item in baseEvent.Value.EnumerateArray())
                {
                    item.WriteTo(writer);
                }

                foreach (JsonElement item in overrideRules.EnumerateArray())
                {
                    item.WriteTo(writer);
                }

                writer.WriteEndArray();
            }
            else
            {
                overrideRules.WriteTo(writer);
            }
        }

        foreach (JsonProperty prop in overrideHooks.EnumerateObject())
        {
            if (written.Add(prop.Name))
            {
                writer.WritePropertyName(prop.Name);
                prop.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
