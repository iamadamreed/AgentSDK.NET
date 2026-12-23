using System.Globalization;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;

namespace AgentSdk.StageGates;

/// <summary>
/// Validates required artifact existence in <see cref="IArtifactStore"/> and evaluates
/// AOT-safe declarative JSON Schema rules using <see cref="JsonDocument"/>.
/// </summary>
/// <remarks>
/// Fails closed with <see cref="GateStatus.FailedTerminal"/> if rules are configured without both
/// <see cref="StageGateContext.ArtifactStore"/> and <see cref="StageGateContext.ArtifactScope"/>.
/// Missing required artifacts, malformed JSON or schemas, and schema constraint violations return
/// <see cref="GateStatus.FailedRetryable"/>.
/// </remarks>
public sealed class ArtifactSchemaStageGate : IStageGate
{
    private readonly ArtifactSchemaRule[] _rules;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtifactSchemaStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="rules">Declarative artifact existence and JSON Schema rules.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    public ArtifactSchemaStageGate(
        string name,
        IReadOnlyList<ArtifactSchemaRule> rules,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(rules);

        Name = name;
        _rules = [.. rules];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public async Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        long startTimestamp = _timeProvider.GetTimestamp();
        if (_rules.Length == 0)
        {
            return new GateVerdict(
                Name,
                GateStatus.Passed,
                [],
                GetElapsedMs(startTimestamp),
                "No artifact schema rules configured.");
        }

        if (context.ArtifactStore is null || string.IsNullOrWhiteSpace(context.ArtifactScope))
        {
            GateFinding finding = new(
                "artifact.store",
                "error",
                null,
                null,
                "ArtifactStore and ArtifactScope must be provided to evaluate artifact schema rules.");

            return new GateVerdict(
                Name,
                GateStatus.FailedTerminal,
                [finding],
                GetElapsedMs(startTimestamp),
                "Artifact store or scope missing.");
        }

        List<GateFinding> findings = [];
        foreach (ArtifactSchemaRule rule in _rules)
        {
            ct.ThrowIfCancellationRequested();
            await EvaluateRuleAsync(context.ArtifactStore, context.ArtifactScope, rule, findings, ct).ConfigureAwait(false);
        }

        GateStatus status = findings.Count == 0 ? GateStatus.Passed : GateStatus.FailedRetryable;
        string summary = findings.Count == 0
            ? string.Create(CultureInfo.InvariantCulture, $"All {_rules.Length} artifact rule(s) passed.")
            : string.Create(CultureInfo.InvariantCulture, $"Artifact validation reported {findings.Count} finding(s).");

        return new GateVerdict(Name, status, findings, GetElapsedMs(startTimestamp), summary);
    }

    private static async Task EvaluateRuleAsync(
        IArtifactStore store,
        string scope,
        ArtifactSchemaRule rule,
        List<GateFinding> findings,
        CancellationToken ct)
    {
        ArtifactEntry? entry = await store.ReadAsync(scope, rule.ArtifactName, ct).ConfigureAwait(false);
        if (entry is null)
        {
            if (rule.Required)
            {
                findings.Add(new GateFinding(
                    "artifact.missing",
                    "error",
                    rule.ArtifactName,
                    null,
                    $"Required artifact '{rule.ArtifactName}' was not found in scope '{scope}'."));
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(rule.JsonSchema))
        {
            ValidateArtifactJson(rule.ArtifactName, entry.Content, rule.JsonSchema, findings);
        }
    }

    private static void ValidateArtifactJson(
        string artifactName,
        string content,
        string schemaJson,
        List<GateFinding> findings)
    {
        JsonDocument schemaDoc;
        try
        {
            schemaDoc = JsonDocument.Parse(schemaJson);
        }
        catch (JsonException ex)
        {
            findings.Add(new GateFinding(
                "artifact.schema_invalid",
                "error",
                artifactName,
                null,
                $"JSON Schema for '{artifactName}' is invalid: {ex.Message}"));
            return;
        }

        using (schemaDoc)
        {
            JsonDocument payloadDoc;
            try
            {
                payloadDoc = JsonDocument.Parse(content);
            }
            catch (JsonException ex)
            {
                findings.Add(new GateFinding(
                    "artifact.json_invalid",
                    "error",
                    artifactName,
                    null,
                    $"Artifact '{artifactName}' is not valid JSON: {ex.Message}"));
                return;
            }

            using (payloadDoc)
            {
                ValidateElement(artifactName, "$", payloadDoc.RootElement, schemaDoc.RootElement, findings);
            }
        }
    }

    private static void ValidateElement(
        string artifactName,
        string jsonPath,
        JsonElement value,
        JsonElement schema,
        List<GateFinding> findings)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("type", out JsonElement typeProp) && !MatchesType(value, typeProp))
        {
            string expected = typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString() ?? "unknown"
                : typeProp.GetRawText();

            findings.Add(new GateFinding(
                "artifact.schema_type",
                "error",
                artifactName,
                null,
                $"Value at '{jsonPath}' does not match expected JSON type '{expected}' (actual: {GetJsonTypeName(value)})."));
            return;
        }

        ValidateConstraints(artifactName, jsonPath, value, schema, findings);

        if (value.ValueKind == JsonValueKind.Object)
        {
            ValidateObject(artifactName, jsonPath, value, schema, findings);
        }
        else if (value.ValueKind == JsonValueKind.Array
            && schema.TryGetProperty("items", out JsonElement itemsSchema))
        {
            ValidateArray(artifactName, jsonPath, value, itemsSchema, findings);
        }
    }

    private static void ValidateConstraints(
        string artifactName,
        string jsonPath,
        JsonElement value,
        JsonElement schema,
        List<GateFinding> findings)
    {
        if (schema.TryGetProperty("enum", out JsonElement enumProp)
            && enumProp.ValueKind == JsonValueKind.Array
            && !MatchesEnum(value, enumProp))
        {
            findings.Add(new GateFinding(
                "artifact.schema_enum",
                "error",
                artifactName,
                null,
                $"Value at '{jsonPath}' is not one of the allowed enum values."));
        }

        if (value.ValueKind == JsonValueKind.String
            && schema.TryGetProperty("minLength", out JsonElement minLengthProp)
            && minLengthProp.TryGetInt32(out int minLength))
        {
            int actualLength = value.GetString()?.Length ?? 0;
            if (actualLength < minLength)
            {
                findings.Add(new GateFinding(
                    "artifact.schema_min_length",
                    "error",
                    artifactName,
                    null,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"String at '{jsonPath}' has length {actualLength}, which is less than minimum {minLength}.")));
            }
        }

        if (value.ValueKind == JsonValueKind.Number
            && schema.TryGetProperty("minimum", out JsonElement minimumProp)
            && TryGetNumericValue(value, out double actualNumber)
            && TryGetNumericValue(minimumProp, out double minimumNumber)
            && actualNumber < minimumNumber)
        {
            findings.Add(new GateFinding(
                "artifact.schema_minimum",
                "error",
                artifactName,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Number at '{jsonPath}' ({actualNumber}) is less than minimum {minimumNumber}.")));
        }
    }

    private static void ValidateObject(
        string artifactName,
        string jsonPath,
        JsonElement value,
        JsonElement schema,
        List<GateFinding> findings)
    {
        if (schema.TryGetProperty("required", out JsonElement requiredProp)
            && requiredProp.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement requiredItem in requiredProp.EnumerateArray())
            {
                if (requiredItem.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string? propName = requiredItem.GetString();
                if (!string.IsNullOrEmpty(propName) && !value.TryGetProperty(propName, out _))
                {
                    findings.Add(new GateFinding(
                        "artifact.schema_required",
                        "error",
                        artifactName,
                        null,
                        $"Object at '{jsonPath}' is missing required property '{propName}'."));
                }
            }
        }

        if (schema.TryGetProperty("properties", out JsonElement propertiesProp)
            && propertiesProp.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty schemaProp in propertiesProp.EnumerateObject())
            {
                if (value.TryGetProperty(schemaProp.Name, out JsonElement childValue))
                {
                    ValidateElement(
                        artifactName,
                        $"{jsonPath}.{schemaProp.Name}",
                        childValue,
                        schemaProp.Value,
                        findings);
                }
            }
        }
    }

    private static void ValidateArray(
        string artifactName,
        string jsonPath,
        JsonElement value,
        JsonElement itemsSchema,
        List<GateFinding> findings)
    {
        int index = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            string itemPath = string.Create(CultureInfo.InvariantCulture, $"{jsonPath}[{index}]");
            ValidateElement(artifactName, itemPath, item, itemsSchema, findings);
            index++;
        }
    }

    private static bool MatchesType(JsonElement value, JsonElement typeSpec)
    {
        if (typeSpec.ValueKind == JsonValueKind.String)
        {
            return MatchesSingleType(value, typeSpec.GetString());
        }

        if (typeSpec.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement candidate in typeSpec.EnumerateArray())
            {
                if (candidate.ValueKind == JsonValueKind.String && MatchesSingleType(value, candidate.GetString()))
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }

    private static bool MatchesSingleType(JsonElement value, string? expectedType) => expectedType switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number
            && (value.TryGetInt64(out _) || (value.TryGetDecimal(out decimal d) && d == decimal.Truncate(d))),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => false,
    };

    private static bool MatchesEnum(JsonElement value, JsonElement enumArray)
    {
        foreach (JsonElement allowed in enumArray.EnumerateArray())
        {
            if (ElementsEqual(value, allowed))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ElementsEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => TryGetNumericValue(left, out double l)
                && TryGetNumericValue(right, out double r)
                && Math.Abs(l - r) == 0d,
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static bool TryGetNumericValue(JsonElement element, out double result)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out result))
        {
            return true;
        }

        result = 0d;
        return false;
    }

    private static string GetJsonTypeName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        _ => "undefined",
    };

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }
}
