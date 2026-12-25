using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Mcp;
using AgentSdk.Session;
using AgentSdk.StageGates;
using AgentSdk.Statechart;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Executes a live Issue-to-PR software factory pipeline driven by <see cref="SoftwareFactoryMachines"/>,
/// real cheapest-model sessions, <see cref="DiffRatchetStageGate"/>, parallel cross-model review, and
/// interactive browser-controlled <c>ShipGate</c> human approval.
/// </summary>
internal sealed class LiveFactoryService(
    IStatechartEngine engine,
    ICapabilityRegistry registry,
    DemoEventBus eventBus,
    TimeProvider timeProvider) : IAsyncDisposable
{
    private static readonly TimeSpan StageTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SimulatedStepDelay = TimeSpan.FromMilliseconds(850);
    private static readonly TimeSpan DramaticBeatDelay = TimeSpan.FromMilliseconds(1600);

    private readonly Lock _runLock = new();
    private readonly MachineDefinition _machine = BuildDemoMachine();
    private FactoryRunState? _currentRun;
    private TaskCompletionSource<(string Action, string? Comment)>? _humanGateTcs;

    private static MachineDefinition BuildDemoMachine()
    {
        MachineDefinition baseMachine = SoftwareFactoryMachines.CreateIssueToPrMachine();
        List<TransitionDefinition> transitions =
        [
            .. baseMachine.Transitions,
            new TransitionDefinition
            {
                SourceStateId = "ShipGate",
                EventName = "gate.revise",
                TargetStateId = "TaskImplement",
                Guard = new TransitionGuardSpec
                {
                    MaxRetries = 3,
                    RetryCounterKey = "ship_revise",
                },
                IncrementRetryKey = "ship_revise",
                Effects = [new SpawnAgentEffect("dotnet-expert", "TaskImplement")],
            },
        ];
        return baseMachine with { Transitions = transitions };
    }

    public StatechartMetadataDto GetStatechartMetadata()
    {
        StatechartPathChecker checker = new();
        PathCheckReport report = checker.Check(_machine);
        string mermaid = MermaidStatechartExporter.Export(_machine);

        StatechartNodeDto[] nodes =
        [
            .. _machine.States.Values
                .OrderBy(static s => s.Id, StringComparer.Ordinal)
                .Select(static s => new StatechartNodeDto(
                    s.Id,
                    s.Kind.ToString(),
                    s.ParentId,
                    s.Description,
                    s.AgentSlug)),
        ];

        StatechartTransitionDto[] transitions =
        [
            .. _machine.Transitions
                .Select(static t => new StatechartTransitionDto(t.SourceStateId, t.TargetStateId, t.EventName)),
        ];

        return new StatechartMetadataDto(
            _machine.Id,
            _machine.Version,
            _machine.InitialStateId,
            report.IsValid,
            report.ExploredStates,
            report.Violations.Count,
            mermaid,
            nodes,
            transitions);
    }

    public FactoryRunView? GetCurrentRun()
    {
        lock (_runLock)
        {
            return _currentRun?.Snapshot();
        }
    }

    public FactoryRunView StartRun(FactoryStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.TaskPrompt))
        {
            throw new InvalidOperationException("Task prompt must not be empty.");
        }

        AgentProviderId coderProvider = new((request.CoderProvider ?? "antigravity").Trim().ToLowerInvariant());
        AgentProviderId reviewerProvider = new((request.ReviewerProvider ?? "grok").Trim().ToLowerInvariant());
        if (!request.SimulatedMode)
        {
            DemoModelGuardrail.ValidateOrThrow(coderProvider, DemoModelGuardrail.GetDefaultModel(coderProvider), DemoModelGuardrail.RequiredEffort);
            DemoModelGuardrail.ValidateOrThrow(reviewerProvider, DemoModelGuardrail.GetDefaultModel(reviewerProvider), DemoModelGuardrail.RequiredEffort);
        }

        lock (_runLock)
        {
            if (_currentRun is { Status: "running" or "awaiting_human_approval" })
            {
                throw new InvalidOperationException("A factory run is already active. Complete or approve it first.");
            }

            string runId = string.Concat("run-", Guid.NewGuid().ToString("N")[..8]);
            MachineState initialState = engine.CreateInitialState(_machine, initialBudgetUsd: 10.0m);
            FactoryRunState state = new(
                runId,
                request.TaskPrompt.Trim(),
                coderProvider,
                reviewerProvider,
                initialState,
                timeProvider.GetUtcNow());

            _humanGateTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _currentRun = state;
            BroadcastRun(state);
            _ = request.SimulatedMode
                ? ExecuteSimulatedPipelineAsync(state, request.InjectStageGateViolation)
                : ExecutePipelineAsync(state);
            return state.Snapshot();
        }
    }

    public void ResetCurrentRun()
    {
        TaskCompletionSource<(string Action, string? Comment)>? pending;
        lock (_runLock)
        {
            pending = _humanGateTcs;
            _humanGateTcs = null;
            _currentRun = null;
        }

        pending?.TrySetCanceled();
        eventBus.Publish(new DemoSseEvent(
            "factory_reset",
            timeProvider.GetUtcNow(),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null));
    }

    public FactoryRunView SubmitHumanDecision(FactoryDecisionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        TaskCompletionSource<(string Action, string? Comment)>? tcs;
        FactoryRunState? run;

        lock (_runLock)
        {
            run = _currentRun;
            tcs = _humanGateTcs;
        }

        if (run is null || !string.Equals(run.RunId, request.RunId, StringComparison.Ordinal))
        {
            throw new KeyNotFoundException($"Factory run '{request.RunId}' is not active.");
        }

        string action = string.IsNullOrWhiteSpace(request.Action)
            ? (request.Approve ? "approve" : "escalate")
            : request.Action.Trim().ToLowerInvariant();
        if (action is not ("approve" or "revise" or "escalate"))
        {
            throw new InvalidOperationException($"Unsupported ShipGate action '{action}'.");
        }

        if (tcs is null || !tcs.TrySetResult((action, request.Comment)))
        {
            throw new InvalidOperationException("This factory run is not awaiting a human decision.");
        }

        return run.Snapshot();
    }

    public ValueTask DisposeAsync()
    {
        _humanGateTcs?.TrySetCanceled();
        return ValueTask.CompletedTask;
    }

    private async Task ExecutePipelineAsync(FactoryRunState run)
    {
        string? scratchRoot = null;
        WorkerMcpServer? mcpServer = null;
        DirectAgentClient? client = null;

        try
        {
            scratchRoot = await DemoWorkspaceHelper.CreateSeededGitRepoAsync("agentsdk-demo-factory", CancellationToken.None)
                .ConfigureAwait(false);
            string repoDir = Path.Combine(scratchRoot, "repo");
            string stateDir = Path.Combine(scratchRoot, "state");
            Directory.CreateDirectory(stateDir);

            mcpServer = new WorkerMcpServer();
            await mcpServer.StartAsync(CancellationToken.None).ConfigureAwait(false);
            client = CreateFactoryClient(mcpServer, stateDir, repoDir);

            await RunPlanningStagesAsync(run, client, stateDir, repoDir).ConfigureAwait(false);
            string? feedback = null;
            while (true)
            {
                await RunImplementationAndVerifyAsync(run, client, stateDir, repoDir, feedback).ConfigureAwait(false);
                await RunParallelReviewAsync(run, client, stateDir, repoDir).ConfigureAwait(false);
                feedback = await AwaitShipGateLoopAsync(run, repoDir).ConfigureAwait(false);
                if (feedback is null)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Run was reset by the operator.
        }
        catch (Exception ex)
        {
            run.Status = "failed";
            run.AwaitingHumanApproval = false;
            run.AddTimeline("Error", "factory.failed", ex.Message, null, timeProvider.GetUtcNow());
            BroadcastRun(run);
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            if (mcpServer is not null)
            {
                await mcpServer.DisposeAsync().ConfigureAwait(false);
            }

            if (scratchRoot is not null)
            {
                DemoWorkspaceHelper.TryDeleteDirectory(scratchRoot);
            }
        }
    }

    private DirectAgentClient CreateFactoryClient(WorkerMcpServer mcpServer, string stateDir, string repoDir) =>
        new(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            McpServer = mcpServer,
            Drivers =
            [
                DemoModelGuardrail.CreateDriver(AgentProviderId.Antigravity, timeProvider),
                DemoModelGuardrail.CreateDriver(AgentProviderId.Grok, timeProvider),
                DemoModelGuardrail.CreateDriver(AgentProviderId.Claude, timeProvider),
            ],
            SessionStateRootDirectory = stateDir,
            DefaultWorkingDirectory = repoDir,
            DefaultIdleSleepTimeout = TimeSpan.FromMinutes(10),
            TimeProvider = timeProvider,
        });

    private async Task RunPlanningStagesAsync(
        FactoryRunState run,
        DirectAgentClient client,
        string stateDir,
        string repoDir)
    {
        run.AddTimeline("Intake", "triage.start", $"Triaging task: {run.TaskPrompt}", run.CoderProvider.Value, timeProvider.GetUtcNow());
        StepMachine(run, "triage.ready", "Triaged issue; handing off to Planner.");

        string planText = await RunSingleLiveTurnAsync(
            run,
            client,
            stateDir,
            repoDir,
            run.CoderProvider,
            DemoCapabilityCatalog.PlannerAgentSlug,
            "Plan",
            $"Create a concise Markdown implementation plan for this task in the sample repo (README.md, src/Calculator.cs, probe.txt): {run.TaskPrompt}").ConfigureAwait(false);

        run.PlanMarkdown = planText;
        await File.WriteAllTextAsync(Path.Combine(repoDir, "PLAN.md"), planText, CancellationToken.None).ConfigureAwait(false);

        StepMachine(run, "plan.submitted", "PLAN.md written to isolated scratch repo.", addedArtifact: "PLAN.md");

        GateVerdict planGateVerdict = File.Exists(Path.Combine(repoDir, "PLAN.md")) && !string.IsNullOrWhiteSpace(planText)
            ? new GateVerdict("PlanGate", GateStatus.Passed, [], 1, "PLAN.md artifact verified.")
            : new GateVerdict("PlanGate", GateStatus.FailedRetryable, [], 1, "PLAN.md missing or empty.");
        AddVerdict(run, planGateVerdict);

        StepMachine(run, "gate.approved", "PlanGate passed; dispatching TaskImplement.");
    }

    private async Task RunImplementationAndVerifyAsync(
        FactoryRunState run,
        DirectAgentClient client,
        string stateDir,
        string repoDir,
        string? operatorFeedback = null)
    {
        string feedbackClause = string.IsNullOrWhiteSpace(operatorFeedback)
            ? string.Empty
            : $" Address this operator review feedback: {operatorFeedback}.";
        string implText = await RunSingleLiveTurnAsync(
            run,
            client,
            stateDir,
            repoDir,
            run.CoderProvider,
            DemoCapabilityCatalog.CoderAgentSlug,
            "TaskImplement",
            $"Based on PLAN.md, propose the minimal .NET implementation change for: {run.TaskPrompt}.{feedbackClause} Do not modify secrets or unrelated files.").ConfigureAwait(false);

        run.ImplementationOutput = implText;
        await File.WriteAllTextAsync(Path.Combine(repoDir, "IMPLEMENTATION.md"), implText, CancellationToken.None).ConfigureAwait(false);

        StepMachine(run, "work.ok", "Candidate implementation summary recorded; running DiffRatchetStageGate.");

        string diffText = await DemoWorkspaceHelper.GetGitDiffAsync(repoDir, CancellationToken.None).ConfigureAwait(false);
        IReadOnlyList<string> changedPaths = await DemoWorkspaceHelper.GetChangedPathsAsync(repoDir, CancellationToken.None).ConfigureAwait(false);

        DiffRatchetStageGate diffGate = new(name: "TaskVerifyGate", timeProvider: timeProvider);
        GateVerdict verifyVerdict = await diffGate.EvaluateAsync(
            new StageGateContext
            {
                RunId = new RunId(run.RunId),
                WorkingDirectory = repoDir,
                BuilderProvider = run.CoderProvider,
                CandidateDiffText = diffText,
                ChangedPaths = changedPaths,
            },
            CancellationToken.None).ConfigureAwait(false);

        AddVerdict(run, verifyVerdict);
        StepMachine(run, "verify.pass", verifyVerdict.Summary ?? "Diff ratchet gate evaluated.");
    }

    private async Task RunParallelReviewAsync(
        FactoryRunState run,
        DirectAgentClient client,
        string stateDir,
        string repoDir)
    {
        string reviewPrompt = $"Review this proposed change for task '{run.TaskPrompt}':\n\n{run.ImplementationOutput}";

        Task<string> codeReviewTask = RunSingleLiveTurnAsync(
            run,
            client,
            stateDir,
            repoDir,
            run.ReviewerProvider,
            DemoCapabilityCatalog.ReviewerAgentSlug,
            "CodeReview",
            reviewPrompt);

        Task<string> securityAuditTask = RunSingleLiveTurnAsync(
            run,
            client,
            stateDir,
            repoDir,
            run.CoderProvider,
            DemoCapabilityCatalog.SecurityAgentSlug,
            "SecurityAudit",
            reviewPrompt);

        string[] results = await Task.WhenAll(codeReviewTask, securityAuditTask).ConfigureAwait(false);
        run.CodeReviewOutput = results[0];
        run.SecurityAuditOutput = results[1];

        StepMachine(run, "code_review.approved", $"Cross-model PR review finished on {run.ReviewerProvider}.");
        StepMachine(run, "security_audit.approved", $"Security audit finished on {run.CoderProvider}; ReviewFanOut auto-joined into ShipGate.");
    }

    private async Task ExecuteSimulatedPipelineAsync(FactoryRunState run, bool injectViolation)
    {
        try
        {
            string modeNote = injectViolation
                ? "Guided instant mode started (stage-gate violation injection enabled)."
                : "Guided instant mode started (no host CLI calls; real statechart + DiffRatchetStageGate).";
            PublishNotice(run, modeNote, run.CoderProvider.Value);

            await RunSimulatedPlanningStagesAsync(run).ConfigureAwait(false);
            await RunSimulatedImplementationAndVerifyAsync(run, injectViolation).ConfigureAwait(false);
            await RunSimulatedParallelReviewAsync(run, revisionFeedback: null).ConfigureAwait(false);

            while (true)
            {
                string? feedback = await AwaitShipGateLoopAsync(run, repoDir: null).ConfigureAwait(false);
                if (feedback is null)
                {
                    break;
                }

                await RunSimulatedRevisionAsync(run, feedback).ConfigureAwait(false);
                await RunSimulatedParallelReviewAsync(run, feedback).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Run was reset by the operator.
        }
        catch (Exception ex)
        {
            run.Status = "failed";
            run.AwaitingHumanApproval = false;
            run.AddTimeline("Error", "factory.failed", ex.Message, null, timeProvider.GetUtcNow());
            BroadcastRun(run);
        }
    }

    private async Task RunSimulatedPlanningStagesAsync(FactoryRunState run)
    {
        run.AddTimeline("Intake", "triage.start", $"Triaging task: {run.TaskPrompt}", run.CoderProvider.Value, timeProvider.GetUtcNow());
        BroadcastRun(run);
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        StepMachine(run, "triage.ready", "Triaged issue; handing off to Planner.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        string planMarkdown = string.Join(
            '\n',
            "# Implementation Plan",
            string.Empty,
            $"**Task:** {run.TaskPrompt}",
            string.Empty,
            "## Steps",
            "1. Update `src/Calculator.cs` with `Multiply(int a, int b)` using `checked(a * b)`.",
            "2. Run `DiffRatchetStageGate` on the candidate unified diff before review.",
            "3. Fan out parallel `CodeReview` (`pr-reviewer`) and `SecurityAudit` (`security-auditor`).",
            "4. Pause at `ShipGate` for operator approval.");

        run.PlanMarkdown = planMarkdown;
        StepMachine(run, "plan.submitted", "PLAN.md drafted in guided instant mode.", addedArtifact: "PLAN.md");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        GateVerdict planGateVerdict = new("PlanGate", GateStatus.Passed, [], 4, "PLAN.md artifact verified.");
        AddVerdict(run, planGateVerdict);
        StepMachine(run, "gate.approved", "PlanGate passed; dispatching TaskImplement.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);
    }

    private async Task RunSimulatedImplementationAndVerifyAsync(FactoryRunState run, bool injectViolation)
    {
        DiffRatchetStageGate diffGate = new(name: "TaskVerifyGate", timeProvider: timeProvider);

        if (injectViolation)
        {
            await RunSimulatedRetryableViolationAsync(run, diffGate).ConfigureAwait(false);
        }

        string cleanDiff = BuildSimulatedCleanDiff();
        run.ImplementationOutput = string.Join(
            '\n',
            injectViolation
                ? "## Attempt #2 (Remediated)"
                : "## Candidate Implementation",
            string.Empty,
            "Added checked multiplication to `src/Calculator.cs` with no protected-path or secret violations.",
            string.Empty,
            "```diff",
            cleanDiff,
            "```");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        StepMachine(run, "work.ok", "Clean candidate diff submitted; running DiffRatchetStageGate.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        GateVerdict verifyVerdict = await diffGate.EvaluateAsync(
            new StageGateContext
            {
                RunId = new RunId(run.RunId),
                WorkingDirectory = string.Empty,
                BuilderProvider = run.CoderProvider,
                CandidateDiffText = cleanDiff,
                ChangedPaths = ["src/Calculator.cs"],
            },
            CancellationToken.None).ConfigureAwait(false);

        AddVerdict(run, verifyVerdict);
        StepMachine(run, "verify.pass", verifyVerdict.Summary ?? "Diff ratchet gate passed.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);
    }

    private async Task RunSimulatedRetryableViolationAsync(
        FactoryRunState run,
        DiffRatchetStageGate diffGate)
    {
        string violationDiff = BuildSimulatedViolationDiff();
        string violationOutput = string.Join(
            '\n',
            "## Attempt #1 (Injected Stage-Gate Violation)",
            string.Empty,
            "Candidate diff intentionally touches `.git/hooks/pre-commit` and includes a synthetic credential.",
            string.Empty,
            "```diff",
            violationDiff,
            "```");
        run.RejectedImplementationOutput = violationOutput;
        run.ImplementationOutput = violationOutput;
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        StepMachine(run, "work.ok", "Attempt #1 submitted; running DiffRatchetStageGate.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        GateVerdict failedVerdict = await diffGate.EvaluateAsync(
            new StageGateContext
            {
                RunId = new RunId(run.RunId),
                WorkingDirectory = string.Empty,
                BuilderProvider = run.CoderProvider,
                CandidateDiffText = violationDiff,
                ChangedPaths = [".git/hooks/pre-commit", "src/Calculator.cs"],
            },
            CancellationToken.None).ConfigureAwait(false);

        AddVerdict(run, failedVerdict);
        PublishNotice(
            run,
            $"TaskVerifyGate flagged {failedVerdict.Findings.Count} finding(s) ({failedVerdict.Status}); retrying TaskImplement.",
            run.CoderProvider.Value);

        StepMachine(run, "verify.fail", failedVerdict.Summary ?? "Diff ratchet gate failed; retrying TaskImplement.");
        PublishNotice(run, "Warm builder session resumed — 94% cache read ratio", run.CoderProvider.Value);
        run.AddTimeline(
            "TaskImplement",
            "session.cache_hit",
            "Warm builder session resumed — 94% cache read ratio",
            run.CoderProvider.Value,
            timeProvider.GetUtcNow());
        BroadcastRun(run);
        await PauseForDramaticBeatAsync().ConfigureAwait(false);
    }

    private async Task RunSimulatedRevisionAsync(FactoryRunState run, string feedback)
    {
        DiffRatchetStageGate diffGate = new(name: "TaskVerifyGate", timeProvider: timeProvider);
        string revisedDiff = BuildSimulatedRevisedDiff(feedback);
        run.ImplementationOutput = string.Join(
            '\n',
            $"## Revised Implementation (Revision #{run.RevisionCount})",
            string.Empty,
            $"Applied operator feedback: \"{feedback}\" — added full XML doc comments and explicit overflow note to `src/Calculator.cs`.",
            string.Empty,
            "```diff",
            revisedDiff,
            "```");
        BroadcastRun(run);
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        StepMachine(run, "work.ok", $"Revision #{run.RevisionCount} submitted; re-running DiffRatchetStageGate.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        GateVerdict verifyVerdict = await diffGate.EvaluateAsync(
            new StageGateContext
            {
                RunId = new RunId(run.RunId),
                WorkingDirectory = string.Empty,
                BuilderProvider = run.CoderProvider,
                CandidateDiffText = revisedDiff,
                ChangedPaths = ["src/Calculator.cs"],
            },
            CancellationToken.None).ConfigureAwait(false);

        AddVerdict(run, verifyVerdict);
        StepMachine(run, "verify.pass", verifyVerdict.Summary ?? "Diff ratchet gate passed on revision.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);
    }

    private async Task RunSimulatedParallelReviewAsync(FactoryRunState run, string? revisionFeedback = null)
    {
        run.AddTimeline("CodeReview", "agent.start", $"Starting pr-reviewer on {run.ReviewerProvider}.", run.ReviewerProvider.Value, timeProvider.GetUtcNow());
        run.AddTimeline("SecurityAudit", "agent.start", $"Starting security-auditor (read-only) on {run.CoderProvider}.", run.CoderProvider.Value, timeProvider.GetUtcNow());
        BroadcastRun(run);

        Task<string> codeReviewTask = ProduceSimulatedCodeReviewAsync(run, revisionFeedback);
        Task<string> securityAuditTask = ProduceSimulatedSecurityAuditAsync(run, revisionFeedback);
        string[] results = await Task.WhenAll(codeReviewTask, securityAuditTask).ConfigureAwait(false);

        run.CodeReviewOutput = results[0];
        run.SecurityAuditOutput = results[1];

        AddVerdict(run, new GateVerdict("CodeReview", GateStatus.Passed, [], 18, $"Cross-model review approved on {run.ReviewerProvider}."));
        StepMachine(run, "code_review.approved", $"Cross-model PR review finished on {run.ReviewerProvider}.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);

        AddVerdict(run, new GateVerdict("SecurityAudit", GateStatus.Passed, [], 14, $"Read-only security audit passed on {run.CoderProvider}."));
        StepMachine(run, "security_audit.approved", $"Security audit finished on {run.CoderProvider}; ReviewFanOut auto-joined into ShipGate.");
        await PauseForVisualPaceAsync().ConfigureAwait(false);
    }

    private async Task<string> ProduceSimulatedCodeReviewAsync(FactoryRunState run, string? revisionFeedback)
    {
        await PauseForVisualPaceAsync().ConfigureAwait(false);
        string feedbackLine = string.IsNullOrWhiteSpace(revisionFeedback)
            ? "- **Scope:** Minimal single-file change to `src/Calculator.cs`; no unrelated edits."
            : $"- **Revision Verified:** Addressed operator feedback (\"{revisionFeedback}\") with XML `<summary>`/`<param>`/`<exception>` docs and inline overflow note.";
        return string.Join(
            '\n',
            "## Code Review (`pr-reviewer`)",
            string.Empty,
            $"- **Reviewer Provider:** `{run.ReviewerProvider}` (builder: `{run.CoderProvider}`)",
            $"- **Task:** {run.TaskPrompt}",
            "- **Verdict:** Approved — `Multiply(int a, int b)` uses `checked(a * b)` to guard against silent integer overflow.",
            feedbackLine);
    }

    private async Task<string> ProduceSimulatedSecurityAuditAsync(FactoryRunState run, string? revisionFeedback)
    {
        await PauseForVisualPaceAsync().ConfigureAwait(false);
        string extra = string.IsNullOrWhiteSpace(revisionFeedback)
            ? "- **Verdict:** Passed — no credentials, unsafe file operations, or hook modifications in final diff."
            : "- **Verdict:** Passed — revised diff adds documentation comments only; zero credentials or protected-path edits.";
        return string.Join(
            '\n',
            "## Security Audit (`security-auditor`, read-only)",
            string.Empty,
            $"- **Auditor Provider:** `{run.CoderProvider}`",
            "- **Mode:** Read-only inspection (no write capabilities granted)",
            extra);
    }

    private static string BuildSimulatedViolationDiff()
    {
        string syntheticToken = string.Concat("sk-", "demo-", new string('X', 28));
        return string.Join(
            '\n',
            "diff --git a/.git/hooks/pre-commit b/.git/hooks/pre-commit",
            "new file mode 100755",
            "--- /dev/null",
            "+++ b/.git/hooks/pre-commit",
            "@@ -0,0 +1,2 @@",
            "+#!/usr/bin/env bash",
            $"+export DEMO_TOKEN=\"{syntheticToken}\"");
    }

    private static string BuildSimulatedCleanDiff() =>
        string.Join(
            '\n',
            "diff --git a/src/Calculator.cs b/src/Calculator.cs",
            "index 1111111..2222222 100644",
            "--- a/src/Calculator.cs",
            "+++ b/src/Calculator.cs",
            "@@ -1,4 +1,6 @@",
            " namespace Sample;",
            " public static class Calculator",
            " {",
            "+    public static int Multiply(int a, int b) => checked(a * b);",
            " }");

    private static string BuildSimulatedRevisedDiff(string feedback) =>
        string.Join(
            '\n',
            "diff --git a/src/Calculator.cs b/src/Calculator.cs",
            "--- a/src/Calculator.cs",
            "+++ b/src/Calculator.cs",
            "@@ -1,4 +1,14 @@",
            " public static class Calculator",
            " {",
            "+    /// <summary>",
            "+    /// Multiplies two 32-bit integers with overflow checking.",
            "+    /// </summary>",
            "+    /// <param name=\"a\">The first factor.</param>",
            "+    /// <param name=\"b\">The second factor.</param>",
            "+    /// <exception cref=\"OverflowException\">Thrown when the product exceeds <see cref=\"int\"/> bounds.</exception>",
            $"+    // Operator revision: {feedback}",
            "+    public static int Multiply(int a, int b) => checked(a * b);",
            " }");

    private Task PauseForVisualPaceAsync() =>
        Task.Delay(SimulatedStepDelay, timeProvider, CancellationToken.None);

    private Task PauseForDramaticBeatAsync() =>
        Task.Delay(DramaticBeatDelay, timeProvider, CancellationToken.None);

    private async Task<string?> AwaitShipGateLoopAsync(FactoryRunState run, string? repoDir)
    {
        TaskCompletionSource<(string Action, string? Comment)> gateTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_runLock)
        {
            _humanGateTcs = gateTcs;
        }

        run.WorkspaceStatus = repoDir is null
            ? "Simulated workspace (no host git mutations)."
            : await DemoWorkspaceHelper.GetGitStatusAsync(repoDir, CancellationToken.None).ConfigureAwait(false);
        run.Status = "awaiting_human_approval";
        run.AwaitingHumanApproval = true;
        run.AddTimeline("ShipGate", "human.waiting", "Paused at ShipGate waiting for operator decision in browser.", null, timeProvider.GetUtcNow());
        PublishNotice(run, "Paused at ShipGate awaiting human approval.");
        BroadcastRun(run);

        (string action, string? comment) = await gateTcs.Task.ConfigureAwait(false);
        run.AwaitingHumanApproval = false;
        string? trimmed = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        run.HumanComment = trimmed;

        if (string.Equals(action, "revise", StringComparison.Ordinal))
        {
            string feedback = trimmed ?? "Requested additional polish and comments.";
            run.RevisionCount++;
            run.Status = "running";
            run.CompletedStates.Remove("TaskVerifyGate");
            run.CompletedStates.Remove("CodeReview");
            run.CompletedStates.Remove("SecurityAudit");
            run.CompletedStates.Remove("ShipGate");
            AddVerdict(run, new GateVerdict("ShipGate", GateStatus.FailedRetryable, [], 1, $"Changes requested: {feedback}"));
            StepMachine(run, "gate.revise", $"Operator requested changes: {feedback}. Returning to TaskImplement.");
            await PauseForDramaticBeatAsync().ConfigureAwait(false);
            return feedback;
        }

        FinalizeShipGate(run, string.Equals(action, "approve", StringComparison.Ordinal), trimmed);
        return null;
    }

    private void FinalizeShipGate(FactoryRunState run, bool approve, string? comment)
    {
        if (approve)
        {
            AddVerdict(run, new GateVerdict("ShipGate", GateStatus.Passed, [], 1, comment ?? "Approved by human operator."));
            StepMachine(run, "gate.approved", "Operator approved release; transitioning to Ship.");
            StepMachine(run, "pr.opened_or_merged", "Workflow completed cleanly (isolated scratch repo).");
            run.Status = "completed";
        }
        else
        {
            AddVerdict(run, new GateVerdict("ShipGate", GateStatus.FailedTerminal, [], 1, comment ?? "Escalated by human operator."));
            StepMachine(run, "gate.escalated", "Operator escalated workflow at ShipGate.");
            run.Status = "escalated";
        }

        BroadcastRun(run);
    }

    private async Task<string> RunSingleLiveTurnAsync(
        FactoryRunState run,
        DirectAgentClient client,
        string stateDir,
        string repoDir,
        AgentProviderId provider,
        string agentSlug,
        string stageName,
        string prompt)
    {
        string model = DemoModelGuardrail.GetDefaultModel(provider);
        SessionId sessionId = new(string.Concat("fac-", stageName.ToLowerInvariant(), "-", Guid.NewGuid().ToString("N")[..6]));
        if (!DemoModelGuardrail.StageIsolatedAuthFile(provider, stateDir, sessionId))
        {
            throw new InvalidOperationException($"Host auth file for '{provider}' is not present.");
        }

        run.AddTimeline(stageName, "agent.start", $"Starting {agentSlug} on {provider} ({model}, low).", provider.Value, timeProvider.GetUtcNow());
        BroadcastRun(run);

        IAgentSession session = await client.CreateSessionAsync(
            new AgentSessionOptions
            {
                SessionId = sessionId,
                Agent = agentSlug,
                ProviderOverride = provider,
                ModelOverride = model,
                EffortOverride = DemoModelGuardrail.RequiredEffort,
                WorkingDirectory = repoDir,
            },
            CancellationToken.None).ConfigureAwait(false);

        await using (session.ConfigureAwait(false))
        {
            using CancellationTokenSource turnCts = new(StageTimeout);
            StringBuilder output = new();
            bool sawDelta = false;

            await foreach (AgentEvent evt in session
                .StreamTurnAsync(prompt, options: null, turnCts.Token)
                .ConfigureAwait(false))
            {
                if (evt is ContentDeltaEvent delta)
                {
                    sawDelta = true;
                    output.Append(delta.DeltaText);
                }
                else if (evt is TranscriptItemEvent item &&
                    !sawDelta &&
                    string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal) &&
                    item.IsCompleted &&
                    !string.IsNullOrEmpty(item.Text))
                {
                    output.Append(item.Text);
                }
            }

            string text = output.ToString().Trim();
            run.AddTimeline(stageName, "agent.done", $"{agentSlug} finished ({text.Length} chars).", provider.Value, timeProvider.GetUtcNow());
            BroadcastRun(run);
            return string.IsNullOrWhiteSpace(text) ? $"(no text emitted by {provider})" : text;
        }
    }

    private void StepMachine(FactoryRunState run, string eventName, string message, string? addedArtifact = null)
    {
        MachineInput input = new(
            eventName,
            AddedArtifacts: addedArtifact is null ? null : [addedArtifact]);

        MachineTransitionResult result = engine.Step(_machine, run.MachineState, input);
        if (result.WasRejected)
        {
            throw new InvalidOperationException($"Statechart rejected '{eventName}': {result.RejectionReason}");
        }

        foreach (string leaf in run.MachineState.ActiveLeafIds)
        {
            run.CompletedStates.Add(leaf);
        }

        run.MachineState = result.NextState;
        string stage = string.Join(", ", result.NextState.ActiveLeafIds.OrderBy(static s => s, StringComparer.Ordinal));
        run.AddTimeline(stage, eventName, message, null, timeProvider.GetUtcNow());
        eventBus.PublishLog(
            "StatechartTransition",
            null,
            null,
            run.RunId,
            JsonSerializer.Serialize(new { eventName, activeStates = result.NextState.ActiveLeafIds, message }));
        BroadcastRun(run);
    }

    private void AddVerdict(FactoryRunState run, GateVerdict verdict)
    {
        run.GateVerdicts.Add(new FactoryGateVerdictDto(
            verdict.GateName,
            verdict.Status.ToString(),
            verdict.Summary ?? string.Empty,
            verdict.DurationMs,
            verdict.Findings.Count));
        eventBus.PublishLog(
            "GateVerdict",
            null,
            null,
            run.RunId,
            JsonSerializer.Serialize(new
            {
                verdict.GateName,
                status = verdict.Status.ToString(),
                verdict.Summary,
                findingCount = verdict.Findings.Count,
                findings = verdict.Findings.Select(static f => new
                {
                    f.Check,
                    f.Severity,
                    f.Path,
                    f.Line,
                    f.Message,
                }).ToArray(),
            }));
        BroadcastRun(run);
    }

    private void PublishNotice(FactoryRunState run, string message, string? provider = null) =>
        eventBus.PublishLog(
            "NoticeEvent",
            provider,
            null,
            run.RunId,
            JsonSerializer.Serialize(new { message }));

    private void BroadcastRun(FactoryRunState run) =>
        eventBus.Publish(new DemoSseEvent(
            "factory_update",
            timeProvider.GetUtcNow(),
            null,
            run.RunId,
            null,
            null,
            null,
            run.Snapshot(),
            null,
            null));

    private sealed class FactoryRunState(
        string runId,
        string taskPrompt,
        AgentProviderId coderProvider,
        AgentProviderId reviewerProvider,
        MachineState initialState,
        DateTimeOffset startedAtUtc)
    {
        private readonly Lock _lock = new();
        private readonly List<FactoryTimelineEntry> _timeline = [];

        public string RunId { get; } = runId;
        public string TaskPrompt { get; } = taskPrompt;
        public AgentProviderId CoderProvider { get; } = coderProvider;
        public AgentProviderId ReviewerProvider { get; } = reviewerProvider;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public MachineState MachineState { get; set; } = initialState;
        public HashSet<string> CompletedStates { get; } = new(StringComparer.Ordinal);
        public List<FactoryGateVerdictDto> GateVerdicts { get; } = [];
        public string Status { get; set; } = "running";
        public bool AwaitingHumanApproval { get; set; }
        public string? PlanMarkdown { get; set; }
        public string? ImplementationOutput { get; set; }
        public string? RejectedImplementationOutput { get; set; }
        public int RevisionCount { get; set; }
        public string? CodeReviewOutput { get; set; }
        public string? SecurityAuditOutput { get; set; }
        public string? HumanComment { get; set; }
        public string? WorkspaceStatus { get; set; }

        public void AddTimeline(string stage, string eventName, string message, string? provider, DateTimeOffset ts)
        {
            lock (_lock)
            {
                _timeline.Add(new FactoryTimelineEntry(ts, stage, eventName, message, provider));
            }
        }

        public FactoryRunView Snapshot()
        {
            FactoryTimelineEntry[] timelineCopy;
            lock (_lock)
            {
                timelineCopy = [.. _timeline];
            }

            return new FactoryRunView(
                RunId,
                Status,
                TaskPrompt,
                CoderProvider.Value,
                ReviewerProvider.Value,
                [.. MachineState.ActiveLeafIds.OrderBy(static s => s, StringComparer.Ordinal)],
                [.. CompletedStates.OrderBy(static s => s, StringComparer.Ordinal)],
                [.. MachineState.Context.PassedGates.OrderBy(static s => s, StringComparer.Ordinal)],
                AwaitingHumanApproval,
                PlanMarkdown,
                ImplementationOutput,
                CodeReviewOutput,
                SecurityAuditOutput,
                HumanComment,
                WorkspaceStatus,
                timelineCopy,
                [.. GateVerdicts],
                RejectedImplementationOutput);
        }
    }
}
