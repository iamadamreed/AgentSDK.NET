using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;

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
    /// <summary>
    /// Standard required handoff artifacts for adversarial cross-model reviews.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultRequiredArtifacts = ["BRIEF.md", "PLAN.md"];

    /// <summary>
    /// Context metadata key that indicates whether a reviewer session may write files.
    /// </summary>
    public const string ReviewerAllowWriteMetadataKey = "reviewer.allow_write";

    /// <summary>
    /// Context metadata key that indicates whether a reviewer session may execute shell commands.
    /// </summary>
    public const string ReviewerAllowShellMetadataKey = "reviewer.allow_shell";

    /// <summary>
    /// Context metadata key that indicates whether a reviewer session is restricted to read-only access.
    /// </summary>
    public const string ReviewerReadOnlyMetadataKey = "reviewer.read_only";

    internal static readonly string ReviewVerdictSchemaJson = ExportReviewVerdictSchema();

    private static string ExportReviewVerdictSchema()
    {
        JsonNode schemaNode = JsonSchemaExporter.GetJsonSchemaAsNode(
            StageGatesJsonContext.Default.ReviewVerdict,
            new JsonSchemaExporterOptions
            {
                TreatNullObliviousAsNonNullable = true,
            });

        return schemaNode.ToJsonString();
    }

    private const string ReadOnlyReviewSystemPrompt =
        "You are an independent read-only code reviewer. Do not modify files or execute mutating commands. " +
        "Evaluate the candidate diff strictly against BRIEF.md and PLAN.md and return a JSON object matching the ReviewVerdict schema.";

    private readonly IAgentClient _agentClient;
    private readonly AgentProviderId _reviewerProvider;
    private readonly string? _reviewerAgentSlug;
    private readonly string? _modelOverride;
    private readonly TimeProvider _timeProvider;
    private readonly string[] _requiredArtifacts;
    private readonly bool _requireCandidateDiff;
    private readonly ToolPolicySpec? _reviewerToolPolicy;

    /// <summary>
    /// Initializes a new instance of the <see cref="CrossModelReviewStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="agentClient">Client used to launch the fresh read-only review session.</param>
    /// <param name="reviewerProvider">Provider identifier that must differ from the builder provider.</param>
    /// <param name="reviewerAgentSlug">Optional canonical reviewer agent slug (defaults to <c>"pr-reviewer"</c>).</param>
    /// <param name="modelOverride">Optional explicit model override for the reviewer session.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    /// <param name="requiredArtifacts">
    /// Optional artifact names that must exist and be non-empty before launching the reviewer session
    /// (for example <see cref="DefaultRequiredArtifacts"/>). Defaults to empty to preserve callers that omit an artifact store.
    /// </param>
    /// <param name="requireCandidateDiff">
    /// Whether non-empty <see cref="StageGateContext.CandidateDiffText"/> is required before launching the reviewer session.
    /// </param>
    /// <param name="reviewerToolPolicy">
    /// Optional tool policy for the reviewer session; policies granting write, edit, or shell-execution capability are rejected.
    /// </param>
    public CrossModelReviewStageGate(
        string name,
        IAgentClient agentClient,
        AgentProviderId reviewerProvider,
        string? reviewerAgentSlug = "pr-reviewer",
        string? modelOverride = null,
        TimeProvider? timeProvider = null,
        IReadOnlyList<string>? requiredArtifacts = null,
        bool requireCandidateDiff = false,
        ToolPolicySpec? reviewerToolPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(agentClient);

        Name = name;
        _agentClient = agentClient;
        _reviewerProvider = reviewerProvider;
        _reviewerAgentSlug = reviewerAgentSlug;
        _modelOverride = modelOverride;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requiredArtifacts = requiredArtifacts is null ? [] : [.. requiredArtifacts];
        _requireCandidateDiff = requireCandidateDiff;
        _reviewerToolPolicy = reviewerToolPolicy;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>Gets the configured required artifact names checked before review execution.</summary>
    public IReadOnlyList<string> RequiredArtifacts => _requiredArtifacts;

    /// <summary>Gets a value indicating whether a non-empty candidate diff is required.</summary>
    public bool RequireCandidateDiff => _requireCandidateDiff;

    /// <summary>Gets the optional tool policy enforced as read-only for the reviewer session.</summary>
    public ToolPolicySpec? ReviewerToolPolicy => _reviewerToolPolicy;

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

        GateVerdict? readOnlyFailure = CheckReadOnlyToolPolicy(context, startTimestamp);
        if (readOnlyFailure is not null)
        {
            return readOnlyFailure;
        }

        string? briefContent = await TryReadArtifactAsync(context, "BRIEF.md", ct).ConfigureAwait(false);
        string? planContent = await TryReadArtifactAsync(context, "PLAN.md", ct).ConfigureAwait(false);

        GateVerdict? inputFailure = await CheckRequiredInputsAsync(context, briefContent, planContent, startTimestamp, ct)
            .ConfigureAwait(false);
        if (inputFailure is not null)
        {
            return inputFailure;
        }

        string promptText = BuildReviewPrompt(briefContent, planContent, context.CandidateDiffText);

        AgentRunRequest request = CreateReviewRequest(context, promptText);
        AgentRunResult result = await _agentClient.RunAsync(request, ct).ConfigureAwait(false);
        return ParseReviewOutcome(result.Turn, startTimestamp);
    }

    private GateVerdict? CheckReadOnlyToolPolicy(StageGateContext context, long startTimestamp)
    {
        if (_reviewerToolPolicy is not null && GrantsMutationCapability(_reviewerToolPolicy, out string? policyReason))
        {
            return CreateReadOnlyViolationVerdict(policyReason!, startTimestamp);
        }

        if (IsMetadataFlagTrue(context.Metadata, ReviewerAllowWriteMetadataKey)
            || IsMetadataFlagTrue(context.Metadata, "review.allow_write"))
        {
            return CreateReadOnlyViolationVerdict(
                "Context metadata grants file-write capability to the cross-model reviewer.",
                startTimestamp);
        }

        if (IsMetadataFlagTrue(context.Metadata, ReviewerAllowShellMetadataKey)
            || IsMetadataFlagTrue(context.Metadata, "review.allow_shell"))
        {
            return CreateReadOnlyViolationVerdict(
                "Context metadata grants shell-execution capability to the cross-model reviewer.",
                startTimestamp);
        }

        if (IsMetadataFlagFalse(context.Metadata, ReviewerReadOnlyMetadataKey)
            || IsMetadataFlagFalse(context.Metadata, "review.read_only"))
        {
            return CreateReadOnlyViolationVerdict(
                "Context metadata disables read-only mode for the cross-model reviewer.",
                startTimestamp);
        }

        return null;
    }

    private GateVerdict CreateReadOnlyViolationVerdict(string reason, long startTimestamp) =>
        new(
            Name,
            GateStatus.FailedTerminal,
            [new GateFinding("review.read_only_violation", "error", null, null, reason)],
            GetElapsedMs(startTimestamp),
            "Cross-model review failed closed: reviewer must remain strictly read-only.");

    private static bool GrantsMutationCapability(ToolPolicySpec policy, out string? reason)
    {
        HashSet<ToolCapability> denied = new(policy.Denied);
        if (policy.Allowed.Contains(ToolCapability.FileWrite) && !denied.Contains(ToolCapability.FileWrite))
        {
            reason = "Reviewer tool policy grants FileWrite capability.";
            return true;
        }

        if (policy.Allowed.Contains(ToolCapability.ShellExec) && !denied.Contains(ToolCapability.ShellExec))
        {
            reason = "Reviewer tool policy grants ShellExec capability.";
            return true;
        }

        if (policy.AllowedShellPrefixes.Count > 0)
        {
            reason = "Reviewer tool policy specifies AllowedShellPrefixes, granting shell execution.";
            return true;
        }

        reason = null;
        return false;
    }

    private async Task<GateVerdict?> CheckRequiredInputsAsync(
        StageGateContext context,
        string? briefContent,
        string? planContent,
        long startTimestamp,
        CancellationToken ct)
    {
        List<GateFinding> missingFindings = [];

        if (_requireCandidateDiff && string.IsNullOrWhiteSpace(context.CandidateDiffText))
        {
            missingFindings.Add(new GateFinding(
                "review.missing_diff",
                "error",
                null,
                null,
                "Candidate diff is missing or empty."));
        }

        foreach (string artifactName in _requiredArtifacts)
        {
            if (string.IsNullOrWhiteSpace(artifactName))
            {
                continue;
            }

            string? content = artifactName.Equals("BRIEF.md", StringComparison.Ordinal)
                ? briefContent
                : artifactName.Equals("PLAN.md", StringComparison.Ordinal)
                    ? planContent
                    : await TryReadArtifactAsync(context, artifactName, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(content))
            {
                missingFindings.Add(new GateFinding(
                    "review.missing_artifact",
                    "error",
                    artifactName,
                    null,
                    $"Required review artifact '{artifactName}' is missing or empty."));
            }
        }

        if (missingFindings.Count == 0)
        {
            return null;
        }

        return new GateVerdict(
            Name,
            GateStatus.FailedRetryable,
            missingFindings,
            GetElapsedMs(startTimestamp),
            "Cross-model review failed closed: required review inputs are missing or empty.");
    }

    private static bool IsMetadataFlagTrue(IReadOnlyDictionary<string, string> metadata, string key) =>
        metadata.TryGetValue(key, out string? value)
        && value.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool IsMetadataFlagFalse(IReadOnlyDictionary<string, string> metadata, string key) =>
        metadata.TryGetValue(key, out string? value)
        && value.Equals("false", StringComparison.OrdinalIgnoreCase);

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
