// Reference composition for M9.2b (Pattern 3): Issue-to-PR Software Factory.
// Copy this file into a host project referencing AgentSdk.Abstractions,
// AgentSdk.Capabilities, AgentSdk.Statechart, AgentSdk.StageGates,
// AgentSdk.WorkQueue, and (for distributed deployments) AgentSdk.Nats.

using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Nats.Queue;
using AgentSdk.StageGates;
using AgentSdk.Statechart;
using AgentSdk.WorkQueue;

namespace AgentSdk.Templates.IssueToPrFactory;

/// <summary>
/// Wired reference composition demonstrating the canonical Issue-to-PR software factory:
/// verified statechart, universal agent bundles compiled across providers, deterministic
/// stage gates, cross-model review independence, risk-triggered human approval, and
/// pluggable in-memory or NATS JetStream work queueing.
/// </summary>
public static class IssueToPrFactorySample
{
    private static readonly string[] DefaultProtectedPaths =
    [
        ".github/workflows/**",
        "Directory.Build.props",
        "Directory.Packages.props",
        "**/*.pem",
        "**/*.key",
        "**/.env*",
    ];

    /// <summary>
    /// Builds and statically verifies the Issue-to-PR statechart, imports and compiles all four
    /// universal agent bundles across Claude, Antigravity, and Grok, constructs the stage-gate
    /// pipeline, and returns a configured <see cref="IssueToPrFactoryWiring"/> instance.
    /// </summary>
    /// <param name="templateDirectory">Path to the <c>templates/issue-to-pr-factory</c> directory.</param>
    /// <param name="processHost">Process host used by <see cref="CommandStageGate"/>.</param>
    /// <param name="reviewerClient">Agent client used to launch fresh read-only review sessions.</param>
    /// <param name="builderProvider">Provider executing the builder session.</param>
    /// <param name="reviewerProvider">Provider executing independent review (must differ from <paramref name="builderProvider"/>).</param>
    /// <param name="securityAuditorProvider">Provider executing the read-only security audit (defaults to Grok).</param>
    /// <param name="solutionPath">Solution or project file passed to <c>dotnet build</c> and <c>dotnet test</c>.</param>
    /// <param name="distributedQueue">Optional <see cref="NatsWorkQueue"/>; falls back to <see cref="InMemoryWorkQueue"/>.</param>
    /// <param name="timeProvider">Optional clock abstraction for deterministic scheduling and timings.</param>
    /// <returns>The verified, ready-to-wire factory composition.</returns>
    public static IssueToPrFactoryWiring Build(
        string templateDirectory,
        IProcessHost processHost,
        IAgentClient reviewerClient,
        AgentProviderId builderProvider,
        AgentProviderId reviewerProvider,
        AgentProviderId? securityAuditorProvider = null,
        string solutionPath = "AgentSdk.slnx",
        NatsWorkQueue? distributedQueue = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateDirectory);
        ArgumentNullException.ThrowIfNull(processHost);
        ArgumentNullException.ThrowIfNull(reviewerClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(solutionPath);

        if (string.Equals(builderProvider.Value, reviewerProvider.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Reviewer provider '{reviewerProvider}' must differ from builder provider '{builderProvider}'.",
                nameof(reviewerProvider));
        }

        AgentProviderId effectiveAuditorProvider = securityAuditorProvider ?? AgentProviderId.Grok;
        TimeProvider clock = timeProvider ?? TimeProvider.System;

        // 1. Construct and statically verify the Issue-to-PR macro/micro statechart.
        MachineDefinition machine = SoftwareFactoryMachines.CreateIssueToPrMachine(
            maxVerifyRetries: 3,
            maxReviewRetries: 2,
            initialBudgetUsd: 10.0m);

        var checker = new StatechartPathChecker();
        PathCheckReport structuralReport = checker.Check(machine, initialBudgetUsd: 10.0m);
        if (!structuralReport.IsValid)
        {
            throw new InvalidOperationException(
                $"Issue-to-PR statechart failed structural verification ({structuralReport.Violations.Count} violation(s)).");
        }

        PathCheckReport gateSafetyReport = checker.CheckMustPassBefore(
            machine,
            targetStateIds: ["Ship", "Done"],
            requiredPassedGates: ["TaskVerifyGate"],
            initialBudgetUsd: 10.0m);
        if (!gateSafetyReport.IsValid)
        {
            throw new InvalidOperationException(
                $"Issue-to-PR statechart failed required-gate ordering check ({gateSafetyReport.Violations.Count} violation(s)).");
        }

        // 2. Import the four universal agent bundles and compile tool policies across providers.
        string agentsDir = Path.Combine(templateDirectory, "agents");
        IReadOnlyDictionary<string, AgentPackage> agents = new Dictionary<string, AgentPackage>(StringComparer.Ordinal)
        {
            ["planner-agent"] = ClaudeMarkdownImporter.ImportAgentFile(Path.Combine(agentsDir, "planner-agent.md")),
            ["dotnet-expert"] = ClaudeMarkdownImporter.ImportAgentFile(Path.Combine(agentsDir, "dotnet-expert.md")),
            ["pr-reviewer"] = ClaudeMarkdownImporter.ImportAgentFile(Path.Combine(agentsDir, "pr-reviewer.md")),
            ["security-auditor"] = ClaudeMarkdownImporter.ImportAgentFile(Path.Combine(agentsDir, "security-auditor.md")),
        };

        IToolPolicyCompiler compiler = new ToolPolicyCompiler();
        AgentProviderId[] targetProviders =
        [
            AgentProviderId.Claude,
            AgentProviderId.Antigravity,
            AgentProviderId.Grok,
        ];

        Dictionary<string, IReadOnlyDictionary<AgentProviderId, CompiledLaunchToolPolicy>> compiledPolicies =
            new(StringComparer.Ordinal);
        foreach ((string slug, AgentPackage package) in agents)
        {
            Dictionary<AgentProviderId, CompiledLaunchToolPolicy> perProvider = [];
            foreach (AgentProviderId provider in targetProviders)
            {
                perProvider[provider] = compiler.Compile(provider, package.Tools);
            }

            compiledPolicies[slug] = perProvider;
        }

        // 3. Configure deterministic and cross-model stage gates.
        string planSchemaJson = File.ReadAllText(Path.Combine(templateDirectory, "schemas", "plan.schema.json"));

        IStageGate planGate = new ArtifactSchemaStageGate(
            name: "PlanGate",
            rules:
            [
                new ArtifactSchemaRule { ArtifactName = "BRIEF.md", Required = true },
                new ArtifactSchemaRule { ArtifactName = "PLAN.md", Required = true },
                new ArtifactSchemaRule
                {
                    ArtifactName = "PLAN.json",
                    Required = true,
                    JsonSchema = planSchemaJson,
                },
            ],
            timeProvider: clock);

        IStageGate buildGate = new CommandStageGate(
            name: "DotnetBuild",
            processHost: processHost,
            executablePath: "dotnet",
            arguments: ["build", solutionPath, "--no-restore", "-c", "Release"],
            timeProvider: clock);

        IStageGate testGate = new CommandStageGate(
            name: "DotnetTest",
            processHost: processHost,
            executablePath: "dotnet",
            arguments: ["test", solutionPath, "--no-build", "-c", "Release"],
            timeProvider: clock);

        IStageGate diffRatchetGate = new DiffRatchetStageGate(
            name: "DiffRatchet",
            protectedPaths: DefaultProtectedPaths,
            rejectSuppressionGrowth: true,
            rejectDeletedTests: true,
            rejectSecrets: true,
            timeProvider: clock);

        IStageGate taskVerifyGate = new CompositeStageGate(
            name: "TaskVerifyGate",
            gates: [diffRatchetGate, buildGate, testGate],
            timeProvider: clock);

        IStageGate codeReviewGate = new CrossModelReviewStageGate(
            name: "CodeReview",
            agentClient: reviewerClient,
            reviewerProvider: reviewerProvider,
            reviewerAgentSlug: "pr-reviewer",
            timeProvider: clock);

        IStageGate securityAuditGate = new CrossModelReviewStageGate(
            name: "SecurityAudit",
            agentClient: reviewerClient,
            reviewerProvider: effectiveAuditorProvider,
            reviewerAgentSlug: "security-auditor",
            timeProvider: clock);

        IStageGate shipGate = new HumanApprovalStageGate(
            name: "ShipGate",
            mode: HumanApprovalMode.AskOnRiskTrigger,
            policy: new RiskTriggerPolicy
            {
                MaxChangedFiles = 20,
                MaxChangedLines = 500,
                UndoWindowDuration = TimeSpan.FromSeconds(60),
            },
            timeProvider: clock);

        // 4. Select distributed NATS JetStream queue or local in-memory fallback.
        IWorkQueue workQueue = distributedQueue is not null
            ? distributedQueue
            : new InMemoryWorkQueue(timeProvider: clock);

        return new IssueToPrFactoryWiring(
            Machine: machine,
            Agents: agents,
            CompiledToolPolicies: compiledPolicies,
            PlanGate: planGate,
            TaskVerifyGate: taskVerifyGate,
            CodeReviewGate: codeReviewGate,
            SecurityAuditGate: securityAuditGate,
            ShipGate: shipGate,
            WorkQueue: workQueue,
            BuilderProvider: builderProvider,
            ReviewerProvider: reviewerProvider,
            SecurityAuditorProvider: effectiveAuditorProvider);
    }

    /// <summary>
    /// Enqueues a capability-routed build task for <c>dotnet-expert</c> onto the configured queue.
    /// </summary>
    public static Task<WorkResult?> EnqueueImplementationTaskAsync(
        IssueToPrFactoryWiring wiring,
        RunId rootRunId,
        string issueNumber,
        string payloadJson,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wiring);
        ArgumentException.ThrowIfNullOrWhiteSpace(issueNumber);
        ArgumentNullException.ThrowIfNull(payloadJson);

        AgentPackage builderAgent = wiring.Agents["dotnet-expert"];
        var item = new WorkItem
        {
            Id = $"issue-{issueNumber}-implement",
            IdempotencyKey = $"issue-to-pr:{rootRunId.Value}:{issueNumber}:implement",
            RootRunId = rootRunId,
            Lane = WorkPriorityLane.P2BatchFactory,
            RoutingMode = RoutingMode.CapabilityPool,
            PayloadType = "issue-to-pr.task-implement",
            PayloadJson = payloadJson,
            RequiredProvider = wiring.BuilderProvider,
            PlacementTags = builderAgent.PlacementTags,
            RequiredToolchains = builderAgent.RequiredToolchains,
            MaxDeliver = 3,
            AckWait = TimeSpan.FromSeconds(60),
        };

        return wiring.WorkQueue.EnqueueAsync(item, ct);
    }
}

/// <summary>
/// Immutable bundle of verified statechart, compiled agent policies, stage gates, and work queue.
/// </summary>
public sealed record IssueToPrFactoryWiring(
    MachineDefinition Machine,
    IReadOnlyDictionary<string, AgentPackage> Agents,
    IReadOnlyDictionary<string, IReadOnlyDictionary<AgentProviderId, CompiledLaunchToolPolicy>> CompiledToolPolicies,
    IStageGate PlanGate,
    IStageGate TaskVerifyGate,
    IStageGate CodeReviewGate,
    IStageGate SecurityAuditGate,
    IStageGate ShipGate,
    IWorkQueue WorkQueue,
    AgentProviderId BuilderProvider,
    AgentProviderId ReviewerProvider,
    AgentProviderId SecurityAuditorProvider);
