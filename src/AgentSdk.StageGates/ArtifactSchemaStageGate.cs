using System.Globalization;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using Corvus.Text.Json;
using Corvus.Text.Json.RuntimeEvaluator;

namespace AgentSdk.StageGates;

/// <summary>
/// Validates required artifact existence in <see cref="IArtifactStore"/> and evaluates
/// AOT-safe declarative JSON Schema (Draft 2020-12) rules using <c>Corvus.Text.Json.Validator</c>.
/// </summary>
/// <remarks>
/// Fails closed with <see cref="GateStatus.FailedTerminal"/> if rules are configured without both
/// <see cref="StageGateContext.ArtifactStore"/> and <see cref="StageGateContext.ArtifactScope"/>.
/// Missing required artifacts, malformed JSON or schemas, and schema constraint violations return
/// <see cref="GateStatus.FailedRetryable"/>.
/// </remarks>
public sealed class ArtifactSchemaStageGate : IStageGate
{
    private static readonly JsonSchemaEvaluatorOptions EvaluatorOptions = new()
    {
        DefaultDialect = JsonSchemaDialect.Draft202012,
        CodeGeneration = JsonSchemaCodeGeneration.Disabled,
        RegexMatchTimeout = TimeSpan.FromSeconds(1),
    };

    private static ReadOnlySpan<byte> SubschemaWrapperMessage => "The value was expected to match the subschema."u8;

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
        if (!TryValidateJsonSyntax(schemaJson, out string? schemaError))
        {
            findings.Add(new GateFinding(
                "artifact.schema_invalid",
                "error",
                artifactName,
                null,
                $"JSON Schema for '{artifactName}' is invalid: {schemaError}"));
            return;
        }

        if (!TryValidateJsonSyntax(content, out string? payloadError))
        {
            findings.Add(new GateFinding(
                "artifact.json_invalid",
                "error",
                artifactName,
                null,
                $"Artifact '{artifactName}' is not valid JSON: {payloadError}"));
            return;
        }

        using JsonSchemaEvaluator? evaluator = TryCompileSchema(artifactName, schemaJson, findings);
        if (evaluator is null)
        {
            return;
        }

        using JsonSchemaResultsCollector collector = JsonSchemaResultsCollector.Create(
            JsonSchemaResultsLevel.Detailed,
            estimatedCapacity: 32);

        bool isValid;
        try
        {
            isValid = evaluator.Evaluate(content, collector);
        }
        catch (Exception ex) when (ex is JsonSchemaEvaluationException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            findings.Add(new GateFinding(
                "artifact.schema_violation",
                "error",
                artifactName,
                null,
                $"Schema evaluation failed for '{artifactName}': {ex.Message}"));
            return;
        }

        if (!isValid)
        {
            CollectFindings(artifactName, collector, findings);
        }
    }

    private static bool TryValidateJsonSyntax(string json, out string? errorMessage)
    {
        try
        {
            using System.Text.Json.JsonDocument _ = System.Text.Json.JsonDocument.Parse(json);
            errorMessage = null;
            return true;
        }
        catch (System.Text.Json.JsonException ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static JsonSchemaEvaluator? TryCompileSchema(
        string artifactName,
        string schemaJson,
        List<GateFinding> findings)
    {
        try
        {
            return JsonSchemaEvaluator.Compile(schemaJson, EvaluatorOptions);
        }
        catch (Exception ex) when (ex is JsonSchemaCompilationException or InvalidOperationException or ArgumentException or Corvus.Text.Json.JsonException or System.Text.Json.JsonException)
        {
            findings.Add(new GateFinding(
                "artifact.schema_invalid",
                "error",
                artifactName,
                null,
                $"JSON Schema for '{artifactName}' is invalid: {ex.Message}"));
            return null;
        }
    }

    private static void CollectFindings(
        string artifactName,
        JsonSchemaResultsCollector collector,
        List<GateFinding> findings)
    {
        HashSet<(string Location, string Check)> seen = [];
        int added = 0;

        foreach (JsonSchemaResultsCollector.Result result in collector.EnumerateResults())
        {
            if (result.IsMatch || result.Message.SequenceEqual(SubschemaWrapperMessage))
            {
                continue;
            }

            string check = MapKeywordToCheck(GetLastPointerSegment(result.SchemaEvaluationLocation));
            string docLocation = result.GetDocumentEvaluationLocationText();
            if (!seen.Add((docLocation, check)))
            {
                continue;
            }

            string displayLocation = docLocation.Length == 0 ? "$" : docLocation;
            string detail = result.Message.IsEmpty
                ? GetFallbackMessage(check)
                : result.GetMessageText();

            findings.Add(new GateFinding(
                check,
                "error",
                artifactName,
                null,
                $"Value at '{displayLocation}' failed schema validation: {detail}"));
            added++;
        }

        if (added == 0)
        {
            findings.Add(new GateFinding(
                "artifact.schema_violation",
                "error",
                artifactName,
                null,
                $"Artifact '{artifactName}' did not satisfy the configured JSON Schema."));
        }
    }

    private static ReadOnlySpan<byte> GetLastPointerSegment(ReadOnlySpan<byte> schemaLocation)
    {
        int slash = schemaLocation.LastIndexOf((byte)'/');
        return slash < 0 ? schemaLocation : schemaLocation[(slash + 1)..];
    }

    private static string MapKeywordToCheck(ReadOnlySpan<byte> keyword)
    {
        if (keyword.SequenceEqual("type"u8))
        {
            return "artifact.schema_type";
        }

        if (keyword.SequenceEqual("required"u8))
        {
            return "artifact.schema_required";
        }

        if (keyword.SequenceEqual("enum"u8))
        {
            return "artifact.schema_enum";
        }

        if (keyword.SequenceEqual("minLength"u8))
        {
            return "artifact.schema_min_length";
        }

        if (keyword.SequenceEqual("minimum"u8))
        {
            return "artifact.schema_minimum";
        }

        if (keyword.SequenceEqual("additionalProperties"u8))
        {
            return "artifact.schema_additional_properties";
        }

        if (keyword.SequenceEqual("oneOf"u8))
        {
            return "artifact.schema_one_of";
        }

        if (keyword.SequenceEqual("pattern"u8))
        {
            return "artifact.schema_pattern";
        }

        return "artifact.schema_violation";
    }

    private static string GetFallbackMessage(string check) =>
        string.Equals(check, "artifact.schema_additional_properties", StringComparison.Ordinal)
            ? "Additional property is not allowed."
            : "Value does not satisfy JSON Schema.";

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }
}
