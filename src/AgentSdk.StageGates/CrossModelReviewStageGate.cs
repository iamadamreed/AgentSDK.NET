using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.StageGates;

/// <summary>
/// Runs an adversarial cross-model review in a fresh read-only session supplied only with
/// <c>BRIEF.md</c>, <c>PLAN.md</c>, and the candidate diff. Enforces in code that the reviewer
/// provider differs from the builder provider, failing closed with <see cref="GateStatus.FailedTerminal"/>.
/// </summary>
/// <remarks>
/// Both missing <see cref="StageGateContext.BuilderProvider"/> and same-provider matches
/// (case-insensitive) terminate immediately with <see cref="GateStatus.FailedTerminal"/>.
/// Any <c>error</c>-severity finding overrides <see cref="ReviewVerdict.Approved"/> to
/// <see cref="GateStatus.FailedRetryable"/>.
/// </remarks>
public sealed class CrossModelReviewStageGate : IStageGate
{
    private const string ReviewVerdictSchemaJson = """
        {
          "type": "object",
          "required": ["approved"],
          "properties": {
            "approved": { "type": "boolean" },
            "summary": { "type": "string" },
            "findings": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["check", "severity", "message"],
                "properties": {
                  "check": { "type": "string" },
                  "severity": { "type": "string" },
                  "path": { "type": "string" },
                  "line": { "type": "integer" },
                  "message": { "type": "string" }
                }
              }
            }
          }
        }
        """;

    private const string ReadOnlyReviewSystemPrompt =
        "You are an independent read-only code reviewer. Do not modify files or execute mutating commands. " +
        "Evaluate the candidate diff strictly against BRIEF.md and PLAN.md and return a JSON object matching the ReviewVerdict schema.";

    private readonly IAgentClient _agentClient;
    private readonly AgentProviderId _reviewerProvider;
    private readonly string? _reviewerAgentSlug;
    private readonly string? _modelOverride;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CrossModelReviewStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="agentClient">Client used to launch the fresh read-only review session.</param>
    /// <param name="reviewerProvider">Provider identifier that must differ from the builder provider.</param>
    /// <param name="reviewerAgentSlug">Optional canonical reviewer agent slug (defaults to <c>"pr-reviewer"</c>).</param>
    /// <param name="modelOverride">Optional explicit model override for the reviewer session.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    public CrossModelReviewStageGate(
        string name,
        IAgentClient agentClient,
        AgentProviderId reviewerProvider,
        string? reviewerAgentSlug = "pr-reviewer",
        string? modelOverride = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(agentClient);

        Name = name;
        _agentClient = agentClient;
        _reviewerProvider = reviewerProvider;
        _reviewerAgentSlug = reviewerAgentSlug;
        _modelOverride = modelOverride;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public async Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        long startTimestamp = _timeProvider.GetTimestamp();

        GateVerdict? independenceFailure = CheckProviderIndependence(context.BuilderProvider, startTimestamp);
        if (independenceFailure is not null)
        {
            return independenceFailure;
        }

        string? briefContent = await TryReadArtifactAsync(context, "BRIEF.md", ct).ConfigureAwait(false);
        string? planContent = await TryReadArtifactAsync(context, "PLAN.md", ct).ConfigureAwait(false);
        string promptText = BuildReviewPrompt(briefContent, planContent, context.CandidateDiffText);

        AgentRunRequest request = CreateReviewRequest(context, promptText);
        AgentRunResult result = await _agentClient.RunAsync(request, ct).ConfigureAwait(false);
        return ParseReviewOutcome(result.Turn, startTimestamp);
    }

    private GateVerdict? CheckProviderIndependence(AgentProviderId? builderProvider, long startTimestamp)
    {
        if (builderProvider is null)
        {
            GateFinding missingBuilder = new(
                "review.independence",
                "error",
                null,
                null,
                "BuilderProvider must be specified to enforce cross-model review independence.");

            return new GateVerdict(
                Name,
                GateStatus.FailedTerminal,
                [missingBuilder],
                GetElapsedMs(startTimestamp),
                "Cross-model review failed closed: builder provider is missing.");
        }

        if (string.Equals(builderProvider.Value.Value, _reviewerProvider.Value, StringComparison.OrdinalIgnoreCase))
        {
            GateFinding violation = new(
                "review.independence",
                "error",
                null,
                null,
                $"Cross-model review independence violated: reviewer provider '{_reviewerProvider}' matches builder provider '{builderProvider.Value}'.");

            return new GateVerdict(
                Name,
                GateStatus.FailedTerminal,
                [violation],
                GetElapsedMs(startTimestamp),
                "Cross-model review failed closed: reviewer provider equals builder provider.");
        }

        return null;
    }

    private AgentRunRequest CreateReviewRequest(StageGateContext context, string promptText)
    {
        return new AgentRunRequest
        {
            Session = new AgentSessionOptions
            {
                RunId = context.RunId,
                Agent = _reviewerAgentSlug,
                ProviderOverride = _reviewerProvider,
                ModelOverride = _modelOverride,
                WorkingDirectory = context.WorkingDirectory,
                SystemPromptOverride = ReadOnlyReviewSystemPrompt,
                OutputJsonSchema = ReviewVerdictSchemaJson,
            },
            Prompt = PromptInput.FromText(promptText),
            CloseAfterRun = true,
        };
    }

    private GateVerdict ParseReviewOutcome(TurnResult turn, long startTimestamp)
    {
        if (turn.Outcome != TurnOutcome.Success)
        {
            GateFinding turnFinding = new(
                "review.turn",
                "error",
                null,
                null,
                $"Reviewer session ended with outcome '{turn.Outcome}'.");

            return new GateVerdict(
                Name,
                GateStatus.FailedRetryable,
                [turnFinding],
                GetElapsedMs(startTimestamp),
                $"Cross-model review did not complete successfully ({turn.Outcome}).");
        }

        string rawJson = ExtractJsonPayload(
            !string.IsNullOrWhiteSpace(turn.StructuredOutputJson)
                ? turn.StructuredOutputJson
                : turn.ResponseText);

        ReviewVerdict? verdict = TryDeserializeVerdict(rawJson, out string? errorMessage);
        if (verdict is null)
        {
            return new GateVerdict(
                Name,
                GateStatus.FailedRetryable,
                [new GateFinding("review.parse", "error", null, null, errorMessage!)],
                GetElapsedMs(startTimestamp),
                "Reviewer returned invalid ReviewVerdict JSON.");
        }

        return BuildVerdictFromReview(verdict, startTimestamp);
    }

    private static ReviewVerdict? TryDeserializeVerdict(string rawJson, out string? errorMessage)
    {
        try
        {
            ReviewVerdict? verdict = JsonSerializer.Deserialize(rawJson, StageGatesJsonContext.Default.ReviewVerdict);
            errorMessage = verdict is null ? "Reviewer returned an empty ReviewVerdict JSON payload." : null;
            return verdict;
        }
        catch (JsonException ex)
        {
            errorMessage = $"Failed to parse ReviewVerdict JSON from reviewer output: {ex.Message}";
            return null;
        }
    }

    private GateVerdict BuildVerdictFromReview(ReviewVerdict verdict, long startTimestamp)
    {
        List<GateFinding> findings = verdict.Findings is null ? [] : [.. verdict.Findings];
        bool hasErrorFinding = findings.Any(
            static f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));

        if (verdict.Approved && !hasErrorFinding)
        {
            return new GateVerdict(
                Name,
                GateStatus.Passed,
                findings,
                GetElapsedMs(startTimestamp),
                verdict.Summary ?? $"Approved by independent reviewer provider '{_reviewerProvider}'.");
        }

        if (findings.Count == 0)
        {
            findings.Add(new GateFinding(
                "review.rejected",
                "error",
                null,
                null,
                verdict.Summary ?? "Independent reviewer rejected the candidate changes."));
        }

        return new GateVerdict(
            Name,
            GateStatus.FailedRetryable,
            findings,
            GetElapsedMs(startTimestamp),
            verdict.Summary ?? $"Changes requested by independent reviewer provider '{_reviewerProvider}'.");
    }

    private static async Task<string?> TryReadArtifactAsync(
        StageGateContext context,
        string name,
        CancellationToken ct)
    {
        if (context.ArtifactStore is null || string.IsNullOrWhiteSpace(context.ArtifactScope))
        {
            return null;
        }

        ArtifactEntry? entry = await context.ArtifactStore
            .ReadAsync(context.ArtifactScope, name, ct)
            .ConfigureAwait(false);

        return entry?.Content;
    }

    private static string BuildReviewPrompt(string? brief, string? plan, string? diff)
    {
        StringBuilder builder = new();
        builder.AppendLine("Review the following candidate diff against BRIEF.md and PLAN.md.");
        builder.AppendLine("Return only a valid ReviewVerdict JSON object.");
        builder.AppendLine();
        builder.AppendLine("## BRIEF.md");
        builder.AppendLine(string.IsNullOrWhiteSpace(brief) ? "(not provided)" : brief);
        builder.AppendLine();
        builder.AppendLine("## PLAN.md");
        builder.AppendLine(string.IsNullOrWhiteSpace(plan) ? "(not provided)" : plan);
        builder.AppendLine();
        builder.AppendLine("## git diff");
        builder.AppendLine("```diff");
        builder.AppendLine(string.IsNullOrWhiteSpace(diff) ? string.Empty : diff);
        builder.AppendLine("```");
        return builder.ToString();
    }

    private static string ExtractJsonPayload(string text)
    {
        string trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        int firstNewline = trimmed.IndexOf('\n', StringComparison.Ordinal);
        if (firstNewline < 0)
        {
            return trimmed;
        }

        int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence <= firstNewline)
        {
            return trimmed[(firstNewline + 1)..].Trim();
        }

        return trimmed[(firstNewline + 1)..lastFence].Trim();
    }

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }
}
