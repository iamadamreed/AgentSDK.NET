namespace AgentSdk.BehaviorTree;

/// <summary>
/// Built-in verified Behavior Tree presets for autonomous software-factory workflows.
/// </summary>
public static class SoftwareFactoryFlows
{
    /// <summary>
    /// Creates the standard Issue-to-PR Behavior Tree flow featuring triage, plan approval gate,
    /// workspace-mutating implementation, bounded verification retries, parallel code/security review fan-out,
    /// multi-outcome ship gate, and gate-guarded shipping.
    /// </summary>
    public static BehaviorTreeDefinition CreateIssueToPrFlow(
        int maxVerifyRetries = 3,
        int maxReviewRetries = 2,
        decimal initialBudgetUsd = 10.0m)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxVerifyRetries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReviewRetries, 1);
        _ = initialBudgetUsd;

        IReadOnlyDictionary<string, BehaviorCountSpec> runCounts = Bt.Counts(
            ("verify_retry", Bt.Count(maxVerifyRetries, CountScope.Run, FlowDirective.Escalate, "Verification retry cap exhausted.")),
            ("review_retry", Bt.Count(maxReviewRetries, CountScope.Run, FlowDirective.Escalate, "Review retry cap exhausted.")),
            ("plan_retry", Bt.Count(maxReviewRetries + 1, CountScope.Run, FlowDirective.Escalate, "Plan revision cap exhausted.")));

        BehaviorNode root = BuildReflexRoot(
            "Issue-to-PR Behavior Tree with global reflexes and verified ship gates.",
            runCounts,
            Bt.Sequence(
                id: "pipeline",
                children: ["Triage", "Plan", "PlanGate", "Implement", "TaskVerifyGate", "ReviewFanOut", "ShipGate", "Ship"]));

        return Bt.Tree(
            id: "issue-to-pr",
            root: root,
            nodes: BuildStandardNodes(),
            doc: "Standard verified Issue-to-PR Behavior Tree flow.");
    }

    /// <summary>
    /// Creates an adaptive 3-tier fallback Issue-to-PR flow trying <c>fast-autofix</c>,
    /// then <c>dotnet-expert-fast</c> with bounded retries, and finally <c>dotnet-expert-frontier</c>,
    /// verifying <c>TaskVerifyGate</c> on every tier before parallel review fan-out and shipping.
    /// </summary>
    public static BehaviorTreeDefinition CreateAdaptiveTieredIssueToPrFlow(
        int maxPlanAttempts = 3,
        int maxFastRetries = 2,
        int maxReviewRevisions = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPlanAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFastRetries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReviewRevisions, 1);

        IReadOnlyDictionary<string, BehaviorCountSpec> runCounts = Bt.Counts(
            ("plan_attempts", Bt.Count(maxPlanAttempts, CountScope.Run, FlowDirective.Escalate, "Plan attempt cap exhausted.")),
            ("fast_retries", Bt.Count(maxFastRetries, CountScope.Run, FlowDirective.Fail, "Fast tier exhausted; escalating to frontier tier.")),
            ("review_revisions", Bt.Count(maxReviewRevisions, CountScope.Run, FlowDirective.Escalate, "Review revision cap exhausted.")));

        BehaviorNode root = BuildReflexRoot(
            "Adaptive 3-tier fallback Issue-to-PR Behavior Tree flow.",
            runCounts,
            Bt.Sequence(
                id: "adaptive-pipeline",
                children: ["Plan", "PlanGate", "AdaptiveImplement", "ReviewFanOut", "ShipGate", "Ship"]));

        return Bt.Tree(
            id: "adaptive-tiered-issue-to-pr",
            root: root,
            nodes: BuildAdaptiveNodes(),
            doc: "Adaptive 3-tier fallback Issue-to-PR Behavior Tree flow.");
    }

    private static SelectNode BuildReflexRoot(
        string doc,
        IReadOnlyDictionary<string, BehaviorCountSpec> counts,
        BehaviorNode pipeline) => Bt.Select(
            id: "root",
            doc: doc,
            counts: counts,
            children:
            [
                Bt.When("PARK", FlowDirective.Park, id: "reflex-park"),
                Bt.When("RESUME", FlowDirective.Resume, id: "reflex-resume"),
                Bt.When("ABORT", FlowDirective.Abort, id: "reflex-abort"),
                Bt.When("ESCALATE", FlowDirective.Escalate, id: "reflex-escalate"),
                pipeline,
            ]);

    private static Dictionary<string, BehaviorNode> BuildStandardNodes() => new(StringComparer.Ordinal)
    {
        ["Triage"] = Bt.Agent("triage-agent", id: "Triage", doneCue: "triage.ready"),
        ["Plan"] = Bt.Agent("planner-agent", id: "Plan", doneCue: "plan.submitted"),
        ["PlanGate"] = BuildPlanGate("plan_retry", "Awaiting plan approval."),
        ["Implement"] = Bt.Agent("coder-agent", id: "Implement", mutatesWorkspace: true, doneCue: "work.ok"),
        ["TaskVerifyGate"] = Bt.Gate(
            "TaskVerifyGate",
            id: "TaskVerifyGate",
            passCue: "verify.pass",
            failCue: "verify.fail",
            markGateOnPass: true,
            clearGatesOnFail: true,
            spendOnFail: "verify_retry",
            onFail: "Implement"),
        ["ReviewFanOut"] = BuildReviewFanOut("review_retry", "Implement"),
        ["CodeReview"] = BuildCodeReviewAgent(),
        ["SecurityAudit"] = BuildSecurityAuditAgent(),
        ["ShipGate"] = BuildShipGate("review_retry", "plan_retry", "Implement", "Awaiting final ship approval."),
        ["Ship"] = BuildShipAgent(),
    };

    private static Dictionary<string, BehaviorNode> BuildAdaptiveNodes() => new(StringComparer.Ordinal)
    {
        ["Plan"] = Bt.Agent("planner-agent", id: "Plan", doneCue: "plan.submitted"),
        ["PlanGate"] = BuildPlanGate("plan_attempts", "Awaiting adaptive plan approval."),
        ["AdaptiveImplement"] = Bt.Fallback(
            id: "AdaptiveImplement",
            otherwise: FlowDirective.Escalate,
            children: ["Tier1Autofix", "Tier2FastExpert", "Tier3FrontierExpert"]),
        ["Tier1Autofix"] = BuildVerifiedTier("Tier1Autofix", "fast-autofix", "Tier1Agent", "Tier1Verify", null, null),
        ["Tier2FastExpert"] = BuildVerifiedTier("Tier2FastExpert", "dotnet-expert-fast", "Tier2Agent", "Tier2Verify", "fast_retries", "Tier2FastExpert"),
        ["Tier3FrontierExpert"] = BuildVerifiedTier("Tier3FrontierExpert", "dotnet-expert-frontier", "Tier3Agent", "Tier3Verify", null, null),
        ["ReviewFanOut"] = BuildReviewFanOut("review_revisions", "AdaptiveImplement"),
        ["CodeReview"] = BuildCodeReviewAgent(),
        ["SecurityAudit"] = BuildSecurityAuditAgent(),
        ["ShipGate"] = BuildShipGate("review_revisions", "plan_attempts", "AdaptiveImplement", "Awaiting final adaptive ship approval."),
        ["Ship"] = BuildShipAgent(),
    };

    private static SequenceNode BuildVerifiedTier(
        string tierId,
        string agentSlug,
        string agentId,
        string gateId,
        string? spendOnFail,
        NextTarget? onFail) => Bt.Sequence(
            id: tierId,
            children:
            [
                Bt.Agent(agentSlug, id: agentId, mutatesWorkspace: true, doneCue: "work.ok"),
                Bt.Gate(
                    "TaskVerifyGate",
                    id: gateId,
                    passCue: "verify.pass",
                    failCue: "verify.fail",
                    clearGatesOnFail: true,
                    spendOnFail: spendOnFail,
                    onFail: onFail),
            ]);

    private static AwaitNode BuildPlanGate(string planCount, string reason) => Bt.Await(
        gateName: "PlanGate",
        reason: reason,
        id: "PlanGate",
        branches:
        [
            Bt.When("gate.approved", FlowDirective.Succeed, markGatePassed: "PlanGate"),
            Bt.When("gate.revise", "Plan", spends: [planCount]),
            Bt.When("gate.escalated", FlowDirective.Escalate),
        ]);

    private static AwaitNode BuildShipGate(string reviewCount, string planCount, string reworkTarget, string reason) => Bt.Await(
        gateName: "ShipGate",
        reason: reason,
        id: "ShipGate",
        branches:
        [
            Bt.When("gate.approved", FlowDirective.Succeed, markGatePassed: "ShipGate"),
            Bt.When("gate.request_code_changes", reworkTarget, spends: [reviewCount]),
            Bt.When("gate.request_replan", "Plan", spends: [planCount]),
            Bt.When("gate.escalated", FlowDirective.Escalate),
        ]);

    private static ParallelNode BuildReviewFanOut(string reviewCount, string onFailTarget) => Bt.Parallel(
        join: ParallelJoinMode.All,
        id: "ReviewFanOut",
        spendOnFail: reviewCount,
        onFail: onFailTarget,
        children: ["CodeReview", "SecurityAudit"]);

    private static AgentNode BuildCodeReviewAgent() => Bt.Agent(
        "pr-reviewer",
        id: "CodeReview",
        doneCue: "code_review.approved",
        failCue: "review.changes_requested");

    private static AgentNode BuildSecurityAuditAgent() => Bt.Agent(
        "security-auditor",
        id: "SecurityAudit",
        doneCue: "security_audit.approved",
        failCue: "review.changes_requested");

    private static AgentNode BuildShipAgent() => Bt.Agent(
        "release-agent",
        id: "Ship",
        requiresGates: ["TaskVerifyGate", "ShipGate"],
        doneCue: "pr.opened_or_merged");
}
