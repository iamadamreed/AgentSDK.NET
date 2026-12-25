namespace AgentSdk.Statechart;

/// <summary>
/// Built-in canonical statechart definitions for software factory workflows.
/// </summary>
public static class SoftwareFactoryMachines
{
    /// <summary>
    /// Creates the issue-to-PR macro/micro orchestration statechart with bounded retry loops,
    /// parallel code review and security audit fan-out/join, required verify gate enforcement,
    /// and global park/resume deep history.
    /// </summary>
    /// <param name="maxVerifyRetries">Maximum number of plan and task verification retries.</param>
    /// <param name="maxReviewRetries">Maximum number of review change-request retries.</param>
    /// <param name="initialBudgetUsd">Initial budget reference in USD (must be non-negative).</param>
    /// <returns>The validated issue-to-PR <see cref="MachineDefinition"/>.</returns>
    public static MachineDefinition CreateIssueToPrMachine(
        int maxVerifyRetries = 3,
        int maxReviewRetries = 2,
        decimal initialBudgetUsd = 10.0m)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxVerifyRetries);
        ArgumentOutOfRangeException.ThrowIfNegative(maxReviewRetries);
        ArgumentOutOfRangeException.ThrowIfNegative(initialBudgetUsd);

        decimal minBudgetGuard = initialBudgetUsd > 0m ? 0.01m : 0m;
        decimal retryCost = initialBudgetUsd > 0m ? 0.50m : 0m;

        var builder = new MachineBuilder("issue-to-pr", "1.0.0")
            .WithInitialState("Intake")
            .WithGlobalParkResume("PARK", "RESUME");

        AddFactoryStates(builder);
        AddPlanningTransitions(builder, maxVerifyRetries, minBudgetGuard, retryCost);
        AddExecutionAndReviewTransitions(builder, maxVerifyRetries, maxReviewRetries, minBudgetGuard, retryCost);
        AddShipTransitions(builder);

        return builder.Build();
    }

    private static void AddFactoryStates(MachineBuilder builder) =>
        builder
            .AddAtomic("Intake", description: "Triage incoming issue", agentSlug: "triage-agent")
            .AddAtomic("Plan", description: "Draft implementation plan", agentSlug: "planner-agent")
            .AddAtomic("PlanGate", description: "Validate implementation plan", requiredStageGate: "PlanGate")
            .AddCompound("DispatchTasks", initialChildId: "TaskImplement", description: "Implement and verify tasks")
            .AddAtomic("TaskImplement", parentId: "DispatchTasks", description: "Implement candidate changes", agentSlug: "dotnet-expert")
            .AddAtomic("TaskVerifyGate", parentId: "DispatchTasks", description: "Deterministic build and test gate", requiredStageGate: "TaskVerifyGate")
            .AddParallel("ReviewFanOut", childIds: ["CodeReviewRegion", "SecurityAuditRegion"], description: "Concurrent review fan-out")
            .AddCompound("CodeReviewRegion", initialChildId: "CodeReview", parentId: "ReviewFanOut")
            .AddAtomic("CodeReview", parentId: "CodeReviewRegion", description: "Adversarial cross-model code review", agentSlug: "pr-reviewer")
            .AddFinal("CodeReviewDone", parentId: "CodeReviewRegion")
            .AddCompound("SecurityAuditRegion", initialChildId: "SecurityAudit", parentId: "ReviewFanOut")
            .AddAtomic("SecurityAudit", parentId: "SecurityAuditRegion", description: "Read-only security audit", agentSlug: "security-auditor")
            .AddFinal("SecurityAuditDone", parentId: "SecurityAuditRegion")
            .AddAtomic("ShipGate", description: "Final release approval gate", requiredStageGate: "ShipGate")
            .AddAtomic("Ship", description: "Open or merge pull request", agentSlug: "release-agent")
            .AddFinal("Done", description: "Workflow completed successfully")
            .AddFinal("Escalated", description: "Escalated to human operator")
            .AddAtomic("Parked", description: "Paused run waiting for resume");

    private static void AddPlanningTransitions(
        MachineBuilder builder,
        int maxVerifyRetries,
        decimal minBudgetGuard,
        decimal retryCost) =>
        builder
            .AddTransition(
                "Intake",
                "triage.ready",
                "Plan",
                effects: [new SpawnAgentEffect("planner-agent", "Plan")])
            .AddTransition(
                "Plan",
                "plan.submitted",
                "PlanGate",
                requiredArtifactAdded: "PLAN.md",
                effects: [new EvaluateGateEffect("PlanGate", "PlanGate")])
            .AddTransition(
                "PlanGate",
                "gate.revise",
                "Plan",
                guard: new TransitionGuardSpec
                {
                    MaxRetries = maxVerifyRetries,
                    RetryCounterKey = "plan_retry",
                    MinRemainingBudgetUsd = minBudgetGuard,
                },
                incrementRetryKey: "plan_retry",
                budgetCostUsd: retryCost,
                effects: [new SpawnAgentEffect("planner-agent", "Plan")],
                clearPassedGates: true)
            .AddTransition(
                "PlanGate",
                "gate.approved",
                "DispatchTasks",
                markGatePassed: "PlanGate",
                effects: [new SpawnAgentEffect("dotnet-expert", "TaskImplement")])
            .AddTransition(
                "PlanGate",
                "gate.escalated",
                "Escalated",
                effects: [new EscalateEffect("Plan gate escalated.", "PlanGate")]);

    private static void AddExecutionAndReviewTransitions(
        MachineBuilder builder,
        int maxVerifyRetries,
        int maxReviewRetries,
        decimal minBudgetGuard,
        decimal retryCost)
    {
        AddTaskVerifyTransitions(builder, maxVerifyRetries, minBudgetGuard, retryCost);
        AddReviewTransitions(builder, maxReviewRetries, minBudgetGuard, retryCost);
    }

    private static void AddTaskVerifyTransitions(
        MachineBuilder builder,
        int maxVerifyRetries,
        decimal minBudgetGuard,
        decimal retryCost) =>
        builder
            .AddTransition(
                "TaskImplement",
                "work.ok",
                "TaskVerifyGate",
                effects: [new EvaluateGateEffect("TaskVerifyGate", "TaskVerifyGate")])
            .AddTransition(
                "TaskVerifyGate",
                "verify.fail",
                "TaskImplement",
                guard: new TransitionGuardSpec
                {
                    MaxRetries = maxVerifyRetries,
                    RetryCounterKey = "verify_retry",
                    MinRemainingBudgetUsd = minBudgetGuard,
                },
                incrementRetryKey: "verify_retry",
                budgetCostUsd: retryCost,
                effects: [new SpawnAgentEffect("dotnet-expert", "TaskImplement")],
                clearPassedGates: true)
            .AddTransition(
                "TaskVerifyGate",
                "verify.pass",
                "ReviewFanOut",
                markGatePassed: "TaskVerifyGate",
                effects:
                [
                    new SpawnAgentEffect("pr-reviewer", "CodeReview"),
                    new SpawnAgentEffect("security-auditor", "SecurityAudit"),
                ])
            .AddTransition(
                "TaskVerifyGate",
                "verify.escalated",
                "Escalated",
                effects: [new EscalateEffect("Task verify gate escalated.", "TaskVerifyGate")]);

    private static void AddReviewTransitions(
        MachineBuilder builder,
        int maxReviewRetries,
        decimal minBudgetGuard,
        decimal retryCost) =>
        builder
            .AddTransition("CodeReview", "code_review.approved", "CodeReviewDone")
            .AddTransition("SecurityAudit", "security_audit.approved", "SecurityAuditDone")
            .AddTransition(
                "ReviewFanOut",
                "@done.ReviewFanOut",
                "ShipGate",
                markGatePassed: "ReviewFanOut",
                effects: [new EvaluateGateEffect("ShipGate", "ShipGate")])
            .AddTransition(
                "ReviewFanOut",
                "review.changes_requested",
                "TaskImplement",
                guard: new TransitionGuardSpec
                {
                    MaxRetries = maxReviewRetries,
                    RetryCounterKey = "review_retry",
                    MinRemainingBudgetUsd = minBudgetGuard,
                },
                incrementRetryKey: "review_retry",
                budgetCostUsd: retryCost,
                effects: [new SpawnAgentEffect("dotnet-expert", "TaskImplement")],
                clearPassedGates: true)
            .AddTransition(
                "ReviewFanOut",
                "review.escalated",
                "Escalated",
                effects: [new EscalateEffect("Review escalated.", "ReviewFanOut")]);

    private static void AddShipTransitions(MachineBuilder builder) =>
        builder
            .AddTransition(
                "ShipGate",
                "gate.approved",
                "Ship",
                guard: new TransitionGuardSpec
                {
                    RequiredPassedGates = ["TaskVerifyGate"],
                },
                markGatePassed: "ShipGate",
                effects: [new SpawnAgentEffect("release-agent", "Ship")])
            .AddTransition(
                "ShipGate",
                "gate.escalated",
                "Escalated",
                effects: [new EscalateEffect("Ship gate escalated.", "ShipGate")])
            .AddTransition(
                "Ship",
                "pr.opened_or_merged",
                "Done",
                guard: new TransitionGuardSpec
                {
                    RequiredPassedGates = ["TaskVerifyGate"],
                },
                effects: [new CompleteRunEffect("done", "Done")])
            .AddTransition(
                "Ship",
                "ship.escalated",
                "Escalated",
                effects: [new EscalateEffect("Ship step escalated.", "Ship")]);
}
