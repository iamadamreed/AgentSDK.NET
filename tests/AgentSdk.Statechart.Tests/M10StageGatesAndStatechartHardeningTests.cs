using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class M10StageGatesAndStatechartHardeningTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // CommandStageGate
    // -------------------------------------------------------------------------

    [Test]
    public async Task CommandStageGate_FailsClosed_When_Output_Is_Truncated_Even_On_ExitZero()
    {
        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 0,
            ExitReason = ProcessExitReason.Normal,
            ExitAfterInitialOutput = true,
            InitialStdoutLines =
            [
                FakeProcessSessionScript.Utf8(new string('x', 200)),
            ],
        });

        CommandStageGate gate = new("build", processHost, "dotnet", ["build"], timeProvider: time, maxOutputBytes: 64);
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            SessionId = new SessionId("sess-trunc"),
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Any(static f =>
            string.Equals(f.Check, "command.output_truncated", StringComparison.Ordinal)
            && string.Equals(f.Severity, "error", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task CommandStageGate_Parses_Trx_File_And_Enforces_RequireExecutedTests_And_FailOnSkippedSuites()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            await VerifyTrxZeroAndSkippedSuitesAsync(tempDir).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectorySafe(tempDir);
        }
    }

    private static async Task VerifyTrxZeroAndSkippedSuitesAsync(string tempDir)
    {
        string trxPath = Path.Combine(tempDir, "results.trx");
        const string zeroTrx = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Completed">
                <Counters total="1" executed="0" passed="0" failed="0" notExecuted="1" />
              </ResultSummary>
              <Results>
                <UnitTestResult testName="SkippedOnlyTest" outcome="NotExecuted" />
              </Results>
            </TestRun>
            """;
        await File.WriteAllTextAsync(trxPath, zeroTrx, Encoding.UTF8).ConfigureAwait(false);

        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        processHost.EnqueueScript(CreateSuccessScript());
        processHost.EnqueueScript(CreateSuccessScript());
        processHost.EnqueueScript(CreateSuccessScript());

        CommandStageGate defaultTestGate = new("test-zero", processHost, "dotnet", ["test"], timeProvider: time, trxPath: trxPath);
        await Assert.That(defaultTestGate.RequireExecutedTests).IsTrue();

        GateVerdict zeroVerdict = await defaultTestGate.EvaluateAsync(new StageGateContext { WorkingDirectory = tempDir }).ConfigureAwait(false);
        await Assert.That(zeroVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(zeroVerdict.Findings.Any(static f => string.Equals(f.Check, "test.zero_executed", StringComparison.Ordinal))).IsTrue();
        await Assert.That(zeroVerdict.Findings.Any(static f =>
            string.Equals(f.Check, "test.skipped", StringComparison.Ordinal)
            && string.Equals(f.Severity, "warning", StringComparison.Ordinal))).IsTrue();

        const string executedWithSkipTrx = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Completed">
                <Counters total="3" executed="2" passed="2" failed="0" notExecuted="1" />
              </ResultSummary>
              <Results>
                <UnitTestResult testName="PendingIntegrationTest" outcome="NotExecuted" />
              </Results>
            </TestRun>
            """;
        await File.WriteAllTextAsync(trxPath, executedWithSkipTrx, Encoding.UTF8).ConfigureAwait(false);

        CommandStageGate warnSkipGate = new("test-warn-skip", processHost, "dotnet", ["test"], timeProvider: time, trxPath: trxPath, failOnSkippedSuites: false);
        GateVerdict warnVerdict = await warnSkipGate.EvaluateAsync(new StageGateContext { WorkingDirectory = tempDir }).ConfigureAwait(false);
        await Assert.That(warnVerdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(warnVerdict.Findings.Any(static f =>
            string.Equals(f.Check, "test.skipped", StringComparison.Ordinal)
            && string.Equals(f.Severity, "warning", StringComparison.Ordinal)
            && f.Message.Contains("PendingIntegrationTest", StringComparison.Ordinal))).IsTrue();

        CommandStageGate failSkipGate = new("test-fail-skip", processHost, "dotnet", ["test"], timeProvider: time, trxPath: trxPath, failOnSkippedSuites: true);
        GateVerdict failVerdict = await failSkipGate.EvaluateAsync(new StageGateContext { WorkingDirectory = tempDir }).ConfigureAwait(false);
        await Assert.That(failVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(failVerdict.Findings.Any(static f =>
            string.Equals(f.Check, "test.skipped", StringComparison.Ordinal)
            && string.Equals(f.Severity, "error", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task CommandStageGate_Parses_Mtp_Summary_And_GoTestJson_Lines()
    {
        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 0,
            ExitReason = ProcessExitReason.Normal,
            ExitAfterInitialOutput = true,
            InitialStdoutLines =
            [
                FakeProcessSessionScript.Utf8("Test run summary: Passed! - App.Tests.dll (net10.0)"),
                FakeProcessSessionScript.Utf8("  total: 4"),
                FakeProcessSessionScript.Utf8("  failed: 0"),
                FakeProcessSessionScript.Utf8("  succeeded: 3"),
                FakeProcessSessionScript.Utf8("  skipped: 1"),
            ],
        });
        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 0,
            ExitReason = ProcessExitReason.Normal,
            ExitAfterInitialOutput = true,
            InitialStdoutLines =
            [
                FakeProcessSessionScript.Utf8("""{"Action":"pass","Package":"example.com/math","Test":"TestAdd"}"""),
                FakeProcessSessionScript.Utf8("""{"Action":"skip","Package":"example.com/empty"}"""),
            ],
        });
        processHost.EnqueueScript(CreateSuccessScript());

        CommandStageGate mtpGate = new("mtp", processHost, "dotnet", ["test"], timeProvider: time);
        GateVerdict mtpVerdict = await mtpGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace" }).ConfigureAwait(false);
        await Assert.That(mtpVerdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(mtpVerdict.Findings.Any(static f => string.Equals(f.Check, "test.skipped", StringComparison.Ordinal))).IsTrue();

        CommandStageGate goGate = new("go-test", processHost, "go", ["test", "-json", "./..."], timeProvider: time, failOnSkippedSuites: true);
        GateVerdict goVerdict = await goGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace" }).ConfigureAwait(false);
        await Assert.That(goVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(goVerdict.Findings.Any(static f =>
            string.Equals(f.Check, "test.skipped", StringComparison.Ordinal)
            && f.Message.Contains("example.com/empty", StringComparison.Ordinal))).IsTrue();

        CommandStageGate missingSummaryGate = new("no-summary", processHost, "dotnet", ["test"], timeProvider: time);
        GateVerdict noSummaryVerdict = await missingSummaryGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace" }).ConfigureAwait(false);
        await Assert.That(noSummaryVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(noSummaryVerdict.Findings.Any(static f => string.Equals(f.Check, "test.zero_executed", StringComparison.Ordinal))).IsTrue();
    }

    // -------------------------------------------------------------------------
    // DiffRatchetStageGate
    // -------------------------------------------------------------------------

    [Test]
    public async Task DiffRatchet_FailsClosed_On_Empty_Diff_When_AllowEmptyDiff_Is_False()
    {
        DiffRatchetStageGate strictGate = new(allowEmptyDiff: false);
        await Assert.That(strictGate.AllowEmptyDiff).IsFalse();

        GateVerdict emptyVerdict = await strictGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            CandidateDiffText = "   \n\t ",
        }).ConfigureAwait(false);

        await Assert.That(emptyVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(emptyVerdict.Findings.Any(static f => string.Equals(f.Check, "diff.empty", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DiffRatchet_Enforces_PerFile_PerFamily_Suppression_Ratchet_Preventing_CrossFile_Trading()
    {
        const string crossFileDiff = """
            diff --git a/src/FileA.cs b/src/FileA.cs
            --- a/src/FileA.cs
            +++ b/src/FileA.cs
            @@ -1,2 +1,1 @@
            -#pragma warning disable CS0168
            -type: ignore
            diff --git a/src/FileB.cs b/src/FileB.cs
            --- a/src/FileB.cs
            +++ b/src/FileB.cs
            @@ -1,0 +1,2 @@
            +#pragma warning disable CS0168
            +<NoWarn>CS1591</NoWarn>
            diff --git a/src/app.ts b/src/app.ts
            @@ -1,0 +1,4 @@
            +// eslint-disable-next-line
            +// @ts-ignore
            +// @ts-expect-error
            +const x = val as unknown as string;
            diff --git a/pkg/service.go b/pkg/service.go
            @@ -1,0 +1,1 @@
            +return nil //nolint:errcheck
            diff --git a/scripts/tool.py b/scripts/tool.py
            @@ -1,0 +1,3 @@
            +run() #nosec
            +x = 1 # noqa
            +token = "placeholder" # gitleaks:allow
            """;

        DiffRatchetStageGate gate = new();
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            CandidateDiffText = crossFileDiff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        HashSet<string> checks = new(verdict.Findings.Select(static f => f.Check), StringComparer.Ordinal);
        await Assert.That(checks).Contains("diff.pragma_disable");
        await Assert.That(checks).Contains("diff.nowarn");
        await Assert.That(checks).Contains("diff.eslint_disable");
        await Assert.That(checks).Contains("diff.ts_ignore");
        await Assert.That(checks).Contains("diff.ts_expect_error");
        await Assert.That(checks).Contains("diff.as_unknown_as");
        await Assert.That(checks).Contains("diff.nolint");
        await Assert.That(checks).Contains("diff.nosec");
        await Assert.That(checks).Contains("diff.noqa");
        await Assert.That(checks).Contains("diff.gitleaks_allow");
        await Assert.That(verdict.Findings.Any(static f =>
            string.Equals(f.Check, "diff.pragma_disable", StringComparison.Ordinal)
            && string.Equals(f.Path, "src/FileB.cs", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DiffRatchet_Blocks_LanguageAware_Skips_MovedOut_Tests_AssertNothing_MockReplacesUnit_And_GitAttributes()
    {
        const string diff = """
            diff --git a/tests/WidgetTests.cs b/src/Widget.cs
            rename from tests/WidgetTests.cs
            rename to src/Widget.cs
            diff --git a/tests/OrderServiceTests.cs b/tests/OrderServiceTests.cs
            @@ -1,0 +1,9 @@
            +var sutMock = new Mock<OrderService>();
            +[Test]
            +public async Task DoesNothing()
            +{
            +    int x = 1;
            +}
            +[Fact]
            +public void Trivial() { Assert.True(true); }
            diff --git a/tests/ui/panel.test.ts b/tests/ui/panel.test.ts
            @@ -1,0 +1,2 @@
            +it.skip("disabled", () => {});
            +expect(true).toBe(true);
            diff --git a/pkg/calc_test.go b/pkg/calc_test.go
            @@ -1,0 +1,1 @@
            +t.Skip("flaky")
            diff --git a/tests/test_billing.py b/tests/test_billing.py
            @@ -1,0 +1,2 @@
            +@pytest.mark.skip
            +assert True
            diff --git a/.gitattributes b/.gitattributes
            @@ -1,0 +1,2 @@
            +*.cs -diff
            +*.png binary
            """;

        DiffRatchetStageGate gate = new();
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            CandidateDiffText = diff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        HashSet<string> checks = new(verdict.Findings.Select(static f => f.Check), StringComparer.Ordinal);
        await Assert.That(checks).Contains("diff.test_moved_out");
        await Assert.That(checks).Contains("diff.mock_replaces_unit");
        await Assert.That(checks).Contains("diff.assert_nothing");
        await Assert.That(checks).Contains("diff.skip_attribute");
        await Assert.That(checks).Contains("diff.gitattributes_hide_diff");

        // Binary asset entry (*.png binary) must not trigger a diff-hiding finding.
        await Assert.That(verdict.Findings.Count(static f =>
            string.Equals(f.Check, "diff.gitattributes_hide_diff", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task DiffRatchet_Does_Not_FalsePositive_On_Normal_Code_And_Interface_Mocks()
    {
        const string cleanDiff = """
            diff --git a/src/OrderService.cs b/src/OrderService.cs
            @@ -1,0 +1,4 @@
            +public IEnumerable<int> TakeRest(IEnumerable<int> items)
            +{
            +    return items.Skip(1);
            +}
            diff --git a/tests/OrderServiceTests.cs b/tests/OrderServiceTests.cs
            @@ -1,0 +1,6 @@
            +[Test]
            +public async Task Uses_Interface_Mock()
            +{
            +    var dep = new Mock<IOrderService>();
            +    await Assert.That(dep.Object).IsNotNull();
            +}
            """;

        DiffRatchetStageGate gate = new();
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            CandidateDiffText = cleanDiff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(verdict.Findings.Count).IsEqualTo(0);
    }

    // -------------------------------------------------------------------------
    // CrossModelReviewStageGate
    // -------------------------------------------------------------------------

    [Test]
    public async Task CrossModelReview_FailsClosed_On_Missing_Required_Artifacts_Or_Diff_And_Write_ToolPolicy()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryArtifactStore store = new(time);
        StubAgentClient client = new();

        CrossModelReviewStageGate strictGate = new(
            "strict-review",
            client,
            AgentProviderId.Antigravity,
            timeProvider: time,
            requiredArtifacts: CrossModelReviewStageGate.DefaultRequiredArtifacts,
            requireCandidateDiff: true);

        GateVerdict missingInputs = await strictGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            BuilderProvider = AgentProviderId.Claude,
            ArtifactStore = store,
            ArtifactScope = "run-1",
        }).ConfigureAwait(false);

        await Assert.That(missingInputs.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(missingInputs.Findings.Count).IsEqualTo(3);
        await Assert.That(client.CallCount).IsEqualTo(0);

        CrossModelReviewStageGate writablePolicyGate = new(
            "write-review",
            client,
            AgentProviderId.Antigravity,
            timeProvider: time,
            reviewerToolPolicy: new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite] });

        GateVerdict writePolicyVerdict = await writablePolicyGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            BuilderProvider = AgentProviderId.Claude,
            CandidateDiffText = "+// ok",
        }).ConfigureAwait(false);

        await Assert.That(writePolicyVerdict.Status).IsEqualTo(GateStatus.FailedTerminal);
        await Assert.That(writePolicyVerdict.Findings[0].Check).IsEqualTo("review.read_only_violation");
        await Assert.That(client.CallCount).IsEqualTo(0);

        GateVerdict metadataViolation = await strictGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            BuilderProvider = AgentProviderId.Claude,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CrossModelReviewStageGate.ReviewerAllowShellMetadataKey] = "true",
            },
        }).ConfigureAwait(false);

        await Assert.That(metadataViolation.Status).IsEqualTo(GateStatus.FailedTerminal);
        await Assert.That(metadataViolation.Findings[0].Check).IsEqualTo("review.read_only_violation");
        await Assert.That(client.CallCount).IsEqualTo(0);
    }

    // -------------------------------------------------------------------------
    // Statechart Hardening
    // -------------------------------------------------------------------------

    [Test]
    public async Task Statechart_Stamps_And_Enforces_DefinitionId_Version_And_StateHash()
    {
        MachineDefinition defV1 = SoftwareFactoryMachines.CreateIssueToPrMachine();
        MachineDefinition defV2 = defV1 with { Version = "2.0.0" };
        MachineDefinition defChanged = new MachineBuilder(defV1.Id, defV1.Version)
            .WithInitialState("Intake")
            .AddAtomic("Intake")
            .AddFinal("Done")
            .AddTransition("Intake", "triage.ready", "Done")
            .Build();

        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(defV1);

        await Assert.That(state.DefinitionId).IsEqualTo(defV1.Id);
        await Assert.That(state.DefinitionVersion).IsEqualTo(defV1.Version);
        await Assert.That(state.StateHash).IsEqualTo(defV1.ComputeHash());

        await Assert.That(engine.Step(defV2, state, new MachineInput("triage.ready")).WasRejected).IsTrue();
        await Assert.That(engine.Step(defChanged, state, new MachineInput("triage.ready")).WasRejected).IsTrue();
        await Assert.That(engine.Step(defV1, state with { StateHash = "deadbeef" }, new MachineInput("triage.ready")).WasRejected).IsTrue();
        await Assert.That(engine.Step(defV1, state with { DefinitionId = null }, new MachineInput("triage.ready")).WasRejected).IsTrue();
    }

    [Test]
    public async Task Statechart_Clears_PassedGates_On_Retry_Back_To_Implement()
    {
        MachineDefinition definition = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(definition, initialBudgetUsd: 10.0m);

        state = engine.Step(definition, state, new MachineInput("triage.ready")).NextState;
        state = engine.Step(definition, state, new MachineInput("plan.submitted", AddedArtifacts: ["PLAN.md"])).NextState;
        state = engine.Step(definition, state, new MachineInput("gate.approved")).NextState;
        state = engine.Step(definition, state, new MachineInput("work.ok")).NextState;
        state = engine.Step(definition, state, new MachineInput("verify.pass")).NextState;

        await Assert.That(state.Context.PassedGates).Contains("TaskVerifyGate");

        MachineTransitionResult revise = engine.Step(definition, state, new MachineInput("review.changes_requested"));
        await Assert.That(revise.WasRejected).IsFalse();
        await Assert.That(revise.NextState.ActiveLeafIds).Contains("TaskImplement");
        await Assert.That(revise.NextState.Context.PassedGates.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Statechart_Enforces_ByOwner_Guard_And_Global_Abort_Escalate_GuardedResume_And_Clock()
    {
        MachineDefinition definition = new MachineBuilder("m10-hardened", "1.0.0")
            .WithInitialState("Work")
            .WithGlobalResumeGuard(new TransitionGuardSpec { RequiredActorRole = "owner" })
            .AddAtomic("Work")
            .AddAtomic("Parked")
            .AddFinal("Aborted")
            .AddFinal("Escalated")
            .AddFinal("Done")
            .AddTransition(
                "Work",
                "approve",
                "Done",
                guard: new TransitionGuardSpec { RequiredActorRole = "owner" })
            .Build();

        StatechartEngine engine = new();
        MachineState initial = engine.CreateInitialState(
            definition,
            initialBudgetUsd: 5.0m,
            initialVariables: new Dictionary<string, string>(StringComparer.Ordinal) { ["owner"] = "lead-eng" });

        // CLOCK increments cleanly without leaving Work.
        MachineTransitionResult tick = engine.Step(definition, initial, new MachineInput("CLOCK", PayloadJson: "2026-12-24T18:01:00Z"));
        await Assert.That(tick.WasRejected).IsFalse();
        await Assert.That(tick.NextState.ActiveLeafIds).Contains("Work");
        await Assert.That(tick.NextState.Context.Variables["clock_tick"]).IsEqualTo("1");
        await Assert.That(tick.NextState.Context.Variables["last_clock_at"]).IsEqualTo("2026-12-24T18:01:00Z");

        // Park and test guarded RESUME.
        MachineState parked = engine.Step(definition, tick.NextState, new MachineInput("PARK")).NextState;
        await Assert.That(engine.Step(definition, parked, new MachineInput("RESUME", By: "guest")).WasRejected).IsTrue();
        MachineTransitionResult resumed = engine.Step(definition, parked, new MachineInput("RESUME", By: "lead-eng"));
        await Assert.That(resumed.WasRejected).IsFalse();
        await Assert.That(resumed.NextState.ActiveLeafIds).Contains("Work");

        // byOwner guard rejects wrong actor and accepts owner.
        await Assert.That(engine.Step(definition, resumed.NextState, new MachineInput("approve", By: "guest")).WasRejected).IsTrue();
        MachineTransitionResult approved = engine.Step(definition, resumed.NextState, new MachineInput("approve", By: "lead-eng"));
        await Assert.That(approved.WasRejected).IsFalse();
        await Assert.That(approved.NextState.IsCompleted).IsTrue();

        // Global ABORT and ESCALATE work even while parked.
        MachineTransitionResult aborted = engine.Step(definition, parked, new MachineInput("ABORT"));
        await Assert.That(aborted.WasRejected).IsFalse();
        await Assert.That(aborted.NextState.ActiveLeafIds).Contains("Aborted");
        await Assert.That(aborted.NextState.IsCompleted).IsTrue();

        MachineTransitionResult escalated = engine.Step(definition, parked, new MachineInput("ESCALATE"));
        await Assert.That(escalated.WasRejected).IsFalse();
        await Assert.That(escalated.NextState.ActiveLeafIds).Contains("Escalated");
        await Assert.That(escalated.NextState.IsCompleted).IsTrue();
    }

    [Test]
    public async Task StatechartPathChecker_Preserves_Invariants_With_ParkResume_And_History_Keys()
    {
        MachineDefinition factory = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartPathChecker checker = new();

        PathCheckReport report = checker.Check(factory);
        await Assert.That(report.IsValid).IsTrue();
        await Assert.That(report.ExploredStates).IsGreaterThan(0);

        PathCheckReport gateReport = checker.CheckMustPassBefore(
            factory,
            targetStateIds: ["Ship", "Done"],
            requiredPassedGates: ["TaskVerifyGate"]);
        await Assert.That(gateReport.IsValid).IsTrue();
    }

    private static FakeProcessSessionScript CreateSuccessScript() => new()
    {
        ExitCode = 0,
        ExitReason = ProcessExitReason.Normal,
        ExitAfterInitialOutput = true,
    };

    private sealed class StubAgentClient : IAgentClient
    {
        public int CallCount { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default)
        {
            CallCount++;
            TurnResult turn = new()
            {
                SessionId = new SessionId("stub-rev"),
                TurnId = "t1",
                SendKey = "k1",
                Outcome = TurnOutcome.Success,
                ResponseText = """{"approved":true,"summary":"ok","findings":[]}""",
            };

            return Task.FromResult(new AgentRunResult(turn, new SessionSnapshot
            {
                SessionId = turn.SessionId,
                Provider = request.Session.ProviderOverride ?? AgentProviderId.Antigravity,
            }));
        }

        public Task<IAgentSession> CreateSessionAsync(AgentSessionOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IAgentSession> AttachSessionAsync(SessionId sessionId, SessionAttachOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IAgentSession> ForkSessionAsync(SessionId sourceSessionId, SessionForkOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<AgentEvent> StreamRunAsync(AgentRunRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(SessionFilter? filter = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
