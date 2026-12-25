using AgentSdk.Abstractions.Security;

namespace AgentSdk.StageGates.Triage;

/// <summary>
/// Deterministic hierarchical presence-then-category triage classifier enforcing code-owned
/// confidence thresholds (<c>&gt; 0.8</c> accept, <c>0.2..0.8</c> unknown/escalate, <c>&lt; 0.2</c> absent),
/// option-order bias detection, prompt-history secret scrubbing via <see cref="SecretRedactor"/>,
/// and accept/change/decline human feedback label capture.
/// </summary>
public sealed class HierarchicalTriageClassifier
{
    /// <summary>Code-owned strict lower bound above which a classification is accepted.</summary>
    public const double AcceptThreshold = 0.8;

    /// <summary>Code-owned strict upper bound below which a signal is rejected as absent.</summary>
    public const double RejectThreshold = 0.2;

    /// <summary>Default maximum permitted confidence drift between forward and reversed option orders.</summary>
    public const double DefaultBiasTolerance = 0.15;

    private readonly TimeProvider _timeProvider;
    private readonly double _biasTolerance;

    /// <summary>
    /// Initializes a new instance of <see cref="HierarchicalTriageClassifier"/>.
    /// </summary>
    /// <param name="timeProvider">Optional clock abstraction for deterministic feedback timestamps.</param>
    /// <param name="biasTolerance">
    /// Maximum allowed absolute confidence difference between forward and reversed option-order
    /// evaluations before flagging option-order bias (<c>[0.0, 1.0]</c>).
    /// </param>
    public HierarchicalTriageClassifier(
        TimeProvider? timeProvider = null,
        double biasTolerance = DefaultBiasTolerance)
    {
        if (!double.IsFinite(biasTolerance) || biasTolerance is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(biasTolerance),
                biasTolerance,
                "Bias tolerance must be a finite value within [0.0, 1.0].");
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        _biasTolerance = biasTolerance;
    }

    /// <summary>
    /// Classifies a raw confidence score against the code-owned triage thresholds.
    /// </summary>
    /// <param name="confidence">Confidence score within <c>[0.0, 1.0]</c>.</param>
    /// <returns>
    /// <see cref="ThresholdDecision.Accept"/> when <c>&gt; 0.8</c>,
    /// <see cref="ThresholdDecision.Absent"/> when <c>&lt; 0.2</c>,
    /// or <see cref="ThresholdDecision.UnknownEscalate"/> when in <c>[0.2, 0.8]</c>.
    /// </returns>
    public static ThresholdDecision ClassifyThreshold(double confidence)
    {
        ValidateConfidence(confidence, nameof(confidence));

        if (confidence > AcceptThreshold)
        {
            return ThresholdDecision.Accept;
        }

        return confidence < RejectThreshold
            ? ThresholdDecision.Absent
            : ThresholdDecision.UnknownEscalate;
    }

    /// <summary>
    /// Evaluates a hierarchical presence-then-category triage decision using code-owned thresholds
    /// and scrubs the supplied prompt history with <see cref="SecretRedactor"/>.
    /// </summary>
    /// <param name="evaluationId">Correlation identifier for this evaluation.</param>
    /// <param name="forwardPass">Primary evaluation performed in canonical option order.</param>
    /// <param name="reversedPass">Optional second evaluation performed in reversed option order for bias detection.</param>
    /// <param name="promptHistory">Optional prompt history entries to scrub for audit persistence.</param>
    public TriageResult Evaluate(
        string evaluationId,
        TriageEvaluation forwardPass,
        TriageEvaluation? reversedPass = null,
        IReadOnlyList<string>? promptHistory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evaluationId);
        ArgumentNullException.ThrowIfNull(forwardPass);

        ThresholdDecision presenceDecision = ClassifyThreshold(forwardPass.PresenceConfidence);
        ScrubbedHistoryResult scrubbed = ScrubPromptHistory(promptHistory ?? []);

        if (reversedPass is not null)
        {
            OrderBiasReport bias = DetectOptionOrderBias(forwardPass, reversedPass);
            if (bias.HasOrderBias)
            {
                return new TriageResult(
                    EvaluationId: evaluationId,
                    PresenceDecision: ThresholdDecision.UnknownEscalate,
                    CategoryDecision: ThresholdDecision.UnknownEscalate,
                    SelectedCategory: null,
                    RequiresEscalation: true,
                    EscalationReason: bias.Reason,
                    OrderBias: bias,
                    ScrubbedPromptHistory: scrubbed);
            }
        }

        if (presenceDecision != ThresholdDecision.Accept)
        {
            return BuildNonAcceptedPresenceResult(evaluationId, presenceDecision, scrubbed);
        }

        return EvaluateCategoryStage(evaluationId, forwardPass, presenceDecision, scrubbed);
    }

    /// <summary>
    /// Detects option-order bias by comparing a forward-order pass with a reversed-order pass.
    /// </summary>
    /// <param name="forwardPass">Evaluation run with canonical option ordering.</param>
    /// <param name="reversedPass">Evaluation run with reversed option ordering.</param>
    public OrderBiasReport DetectOptionOrderBias(TriageEvaluation forwardPass, TriageEvaluation reversedPass)
    {
        ArgumentNullException.ThrowIfNull(forwardPass);
        ArgumentNullException.ThrowIfNull(reversedPass);

        ThresholdDecision fwdPresence = ClassifyThreshold(forwardPass.PresenceConfidence);
        ThresholdDecision revPresence = ClassifyThreshold(reversedPass.PresenceConfidence);
        double presenceDelta = Math.Abs(forwardPass.PresenceConfidence - reversedPass.PresenceConfidence);
        double catDelta = ComputeCategoryDelta(forwardPass, reversedPass);

        string? reason = DetectBiasReason(fwdPresence, revPresence, presenceDelta, forwardPass, reversedPass, catDelta);
        return new OrderBiasReport(
            HasOrderBias: reason is not null,
            PresenceConfidenceDelta: presenceDelta,
            CategoryConfidenceDelta: catDelta,
            Reason: reason);
    }

    private string? DetectBiasReason(
        ThresholdDecision fwdPresence,
        ThresholdDecision revPresence,
        double presenceDelta,
        TriageEvaluation forwardPass,
        TriageEvaluation reversedPass,
        double catDelta)
    {
        if (fwdPresence != revPresence)
        {
            return "option_order_bias_presence_flip";
        }

        if (presenceDelta > _biasTolerance)
        {
            return "option_order_bias_presence_drift";
        }

        if (fwdPresence != ThresholdDecision.Accept)
        {
            return null;
        }

        string? fwdCat = string.IsNullOrWhiteSpace(forwardPass.Category) ? null : forwardPass.Category.Trim();
        string? revCat = string.IsNullOrWhiteSpace(reversedPass.Category) ? null : reversedPass.Category.Trim();
        if (!string.Equals(fwdCat, revCat, StringComparison.OrdinalIgnoreCase))
        {
            return "option_order_bias_category_flip";
        }

        return catDelta > _biasTolerance ? "option_order_bias_category_drift" : null;
    }

    private static TriageResult BuildNonAcceptedPresenceResult(
        string evaluationId,
        ThresholdDecision presenceDecision,
        ScrubbedHistoryResult scrubbed)
    {
        bool escalate = presenceDecision == ThresholdDecision.UnknownEscalate;
        return new TriageResult(
            EvaluationId: evaluationId,
            PresenceDecision: presenceDecision,
            CategoryDecision: null,
            SelectedCategory: null,
            RequiresEscalation: escalate,
            EscalationReason: escalate ? "presence_uncertain" : null,
            OrderBias: null,
            ScrubbedPromptHistory: scrubbed);
    }

    private static TriageResult EvaluateCategoryStage(
        string evaluationId,
        TriageEvaluation forwardPass,
        ThresholdDecision presenceDecision,
        ScrubbedHistoryResult scrubbed)
    {
        if (string.IsNullOrWhiteSpace(forwardPass.Category) || forwardPass.CategoryConfidence is null)
        {
            return new TriageResult(
                EvaluationId: evaluationId,
                PresenceDecision: presenceDecision,
                CategoryDecision: ThresholdDecision.UnknownEscalate,
                SelectedCategory: null,
                RequiresEscalation: true,
                EscalationReason: "category_missing",
                OrderBias: null,
                ScrubbedPromptHistory: scrubbed);
        }

        ThresholdDecision categoryDecision = ClassifyThreshold(forwardPass.CategoryConfidence.Value);
        bool categoryAccepted = categoryDecision == ThresholdDecision.Accept;
        return new TriageResult(
            EvaluationId: evaluationId,
            PresenceDecision: presenceDecision,
            CategoryDecision: categoryDecision,
            SelectedCategory: categoryAccepted ? forwardPass.Category.Trim() : null,
            RequiresEscalation: !categoryAccepted,
            EscalationReason: categoryAccepted ? null : "category_uncertain",
            OrderBias: null,
            ScrubbedPromptHistory: scrubbed);
    }

    /// <summary>
    /// Redacts secrets from every entry in <paramref name="promptHistory"/> using <see cref="SecretRedactor"/>.
    /// </summary>
    /// <param name="promptHistory">Raw prompt history entries.</param>
    public static ScrubbedHistoryResult ScrubPromptHistory(IReadOnlyList<string> promptHistory)
    {
        ArgumentNullException.ThrowIfNull(promptHistory);

        if (promptHistory.Count == 0)
        {
            return new ScrubbedHistoryResult([], RedactedEntryCount: 0);
        }

        List<string> scrubbed = new(promptHistory.Count);
        int redactedCount = 0;

        foreach (string entry in promptHistory)
        {
            string redacted = SecretRedactor.Redact(entry);
            if (!string.Equals(redacted, entry ?? string.Empty, StringComparison.Ordinal))
            {
                redactedCount++;
            }

            scrubbed.Add(redacted);
        }

        return new ScrubbedHistoryResult(scrubbed, redactedCount);
    }

    /// <summary>
    /// Captures a human accept, change, or decline feedback label for a triage result,
    /// scrubbing any rationale text with <see cref="SecretRedactor"/>.
    /// </summary>
    /// <param name="result">Triage result being reviewed by a human.</param>
    /// <param name="action">Feedback action (<see cref="HumanFeedbackAction.Accept"/>, <see cref="HumanFeedbackAction.Change"/>, or <see cref="HumanFeedbackAction.Decline"/>).</param>
    /// <param name="correctedCategory">Required corrected category when <paramref name="action"/> is <see cref="HumanFeedbackAction.Change"/>.</param>
    /// <param name="rationale">Optional reviewer rationale scrubbed before storage.</param>
    public TriageFeedbackLabel RecordFeedback(
        TriageResult result,
        HumanFeedbackAction action,
        string? correctedCategory = null,
        string? rationale = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (action == HumanFeedbackAction.Change && string.IsNullOrWhiteSpace(correctedCategory))
        {
            throw new ArgumentException("CorrectedCategory is required when action is Change.", nameof(correctedCategory));
        }

        if (action != HumanFeedbackAction.Change && !string.IsNullOrWhiteSpace(correctedCategory))
        {
            throw new ArgumentException("CorrectedCategory may only be specified when action is Change.", nameof(correctedCategory));
        }

        string? scrubbedRationale = string.IsNullOrWhiteSpace(rationale)
            ? null
            : SecretRedactor.Redact(rationale.Trim());

        return new TriageFeedbackLabel(
            EvaluationId: result.EvaluationId,
            Action: action,
            CorrectedCategory: action == HumanFeedbackAction.Change ? correctedCategory!.Trim() : null,
            Rationale: scrubbedRationale,
            RecordedAtUtc: _timeProvider.GetUtcNow());
    }

    private static double ComputeCategoryDelta(TriageEvaluation forwardPass, TriageEvaluation reversedPass)
    {
        if (forwardPass.CategoryConfidence is { } fwd)
        {
            ValidateConfidence(fwd, nameof(forwardPass));
        }

        if (reversedPass.CategoryConfidence is { } rev)
        {
            ValidateConfidence(rev, nameof(reversedPass));
        }

        if (forwardPass.CategoryConfidence is null || reversedPass.CategoryConfidence is null)
        {
            return 0.0;
        }

        return Math.Abs(forwardPass.CategoryConfidence.Value - reversedPass.CategoryConfidence.Value);
    }

    private static void ValidateConfidence(double confidence, string paramName)
    {
        if (!double.IsFinite(confidence) || confidence is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                confidence,
                "Confidence score must be a finite value within [0.0, 1.0].");
        }
    }

    /// <summary>Code-owned threshold classification outcome.</summary>
    public enum ThresholdDecision
    {
        /// <summary>Confidence strictly below <see cref="RejectThreshold"/> (<c>&lt; 0.2</c>).</summary>
        Absent = 0,

        /// <summary>Confidence within <c>[0.2, 0.8]</c> requiring human escalation.</summary>
        UnknownEscalate = 1,

        /// <summary>Confidence strictly above <see cref="AcceptThreshold"/> (<c>&gt; 0.8</c>).</summary>
        Accept = 2,
    }

    /// <summary>Human review label action captured for triage feedback loops.</summary>
    public enum HumanFeedbackAction
    {
        /// <summary>Human accepts the triage decision as emitted.</summary>
        Accept = 0,

        /// <summary>Human overrides the selected category.</summary>
        Change = 1,

        /// <summary>Human declines the triage decision.</summary>
        Decline = 2,
    }

    /// <summary>Single-pass model evaluation input for hierarchical triage.</summary>
    /// <param name="PresenceConfidence">Stage 1 signal presence confidence in <c>[0.0, 1.0]</c>.</param>
    /// <param name="Category">Stage 2 category label, when evaluated.</param>
    /// <param name="CategoryConfidence">Stage 2 category confidence in <c>[0.0, 1.0]</c>, when evaluated.</param>
    public sealed record TriageEvaluation(
        double PresenceConfidence,
        string? Category = null,
        double? CategoryConfidence = null);

    /// <summary>Result of comparing forward-order and reversed-order evaluations.</summary>
    /// <param name="HasOrderBias">True when option-order bias was detected.</param>
    /// <param name="PresenceConfidenceDelta">Absolute confidence drift on Stage 1 presence.</param>
    /// <param name="CategoryConfidenceDelta">Absolute confidence drift on Stage 2 category.</param>
    /// <param name="Reason">Machine-readable bias reason code when biased.</param>
    public sealed record OrderBiasReport(
        bool HasOrderBias,
        double PresenceConfidenceDelta,
        double CategoryConfidenceDelta,
        string? Reason);

    /// <summary>Prompt history after secret redaction.</summary>
    /// <param name="Entries">Redacted history entries.</param>
    /// <param name="RedactedEntryCount">Number of entries modified by <see cref="SecretRedactor"/>.</param>
    public sealed record ScrubbedHistoryResult(
        IReadOnlyList<string> Entries,
        int RedactedEntryCount);

    /// <summary>Final deterministic hierarchical triage decision.</summary>
    /// <param name="EvaluationId">Correlation identifier.</param>
    /// <param name="PresenceDecision">Stage 1 threshold decision.</param>
    /// <param name="CategoryDecision">Stage 2 threshold decision, or null when Stage 1 short-circuited.</param>
    /// <param name="SelectedCategory">Accepted category label, or null when rejected/escalated.</param>
    /// <param name="RequiresEscalation">True when human escalation is required.</param>
    /// <param name="EscalationReason">Machine-readable escalation reason code, if escalated.</param>
    /// <param name="OrderBias">Option-order bias comparison report when a reversed pass was supplied.</param>
    /// <param name="ScrubbedPromptHistory">Redacted prompt history entries.</param>
    public sealed record TriageResult(
        string EvaluationId,
        ThresholdDecision PresenceDecision,
        ThresholdDecision? CategoryDecision,
        string? SelectedCategory,
        bool RequiresEscalation,
        string? EscalationReason,
        OrderBiasReport? OrderBias,
        ScrubbedHistoryResult ScrubbedPromptHistory);

    /// <summary>Captured human feedback label bound to a triage evaluation.</summary>
    /// <param name="EvaluationId">Correlation identifier of the reviewed evaluation.</param>
    /// <param name="Action">Human review action.</param>
    /// <param name="CorrectedCategory">Replacement category when <paramref name="Action"/> is <see cref="HumanFeedbackAction.Change"/>.</param>
    /// <param name="Rationale">Secret-scrubbed reviewer rationale.</param>
    /// <param name="RecordedAtUtc">UTC timestamp recorded from <see cref="TimeProvider"/>.</param>
    public sealed record TriageFeedbackLabel(
        string EvaluationId,
        HumanFeedbackAction Action,
        string? CorrectedCategory,
        string? Rationale,
        DateTimeOffset RecordedAtUtc);
}
