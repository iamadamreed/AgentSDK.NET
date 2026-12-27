using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class M10StageGatesAndBehaviorTreeHardeningTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);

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
            InitialStdoutLines = [FakeProcessSessionScript.Utf8(new string('x', 200))],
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

        CommandStageGate failSkipGate = new("test-fail-skip", processHost, "dotnet", ["test"], timeProvider: time, trxPath: trxPath, failOnSkippedSuites: true);
        GateVerdict failVerdict = await failSkipGate.EvaluateAsync(new StageGateContext { WorkingDirectory = tempDir }).ConfigureAwait(false);
        await Assert.That(failVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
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

        CommandStageGate goGate = new("go-test", processHost, "go", ["test", "-json", "./..."], timeProvider: time, failOnSkippedSuites: true);
        GateVerdict goVerdict = await goGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace" }).ConfigureAwait(false);
        await Assert.That(goVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);

        CommandStageGate missingSummaryGate = new("no-summary", processHost, "dotnet", ["test"], timeProvider: time);
        GateVerdict noSummaryVerdict = await missingSummaryGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace" }).ConfigureAwait(false);
        await Assert.That(noSummaryVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
    }

    [Test]
    public async Task DiffRatchet_FailsClosed_On_Empty_Diff_And_Blocks_Suppressions()
    {
        DiffRatchetStageGate strictGate = new(allowEmptyDiff: false);
        GateVerdict emptyVerdict = await strictGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace",
            CandidateDiffText = "   \n\t ",
        }).ConfigureAwait(false);
        await Assert.That(emptyVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);

        const string crossFileDiff = """
            diff --git a/src/FileA.cs b/src/FileA.cs
            @@ -1,2 +1,1 @@
            -#pragma warning disable CS0168
            diff --git a/src/FileB.cs b/src/FileB.cs
            @@ -1,0 +1,2 @@
            +#pragma warning disable CS0168
            +<NoWarn>CS1591</NoWarn>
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
    }

    [Test]
    public async Task CrossModelReview_FailsClosed_On_Missing_Inputs_And_Write_ToolPolicy()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryArtifactStore store = new(time);
        FakeAgentClient client = new();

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
        await Assert.That(client.RunRequests.Count).IsEqualTo(0);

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
    }

    [Test]
    public async Task BehaviorTree_Stamps_And_Enforces_FlowId_Version_And_FlowHash()
    {
        BehaviorTreeDefinition defV1 = SoftwareFactoryFlows.CreateIssueToPrFlow();
        BehaviorTreeDefinition defV2 = defV1 with { Version = "2.0.0" };
        BehaviorTreeDefinition defChanged = Bt.Tree(
            defV1.Id,
            Bt.Agent("coder", id: "single", doneCue: "triage.ready"));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(defV1);

        await Assert.That(state.FlowId).IsEqualTo(defV1.Id);
        await Assert.That(state.FlowVersion).IsEqualTo(defV1.Version);
        await Assert.That(state.FlowHash).IsEqualTo(defV1.ComputeHash());

        await Assert.That(engine.Step(defV2, state, new BehaviorInput("triage.ready")).WasRejected).IsTrue();
        await Assert.That(engine.Step(defChanged, state, new BehaviorInput("triage.ready")).WasRejected).IsTrue();
        await Assert.That(engine.Step(defV1, state with { FlowHash = "deadbeef" }, new BehaviorInput("triage.ready")).WasRejected).IsTrue();
    }

    [Test]
    public async Task BehaviorTree_Clears_PassedGates_On_Retry_Back_To_Implement()
    {
        BehaviorTreeDefinition flow = SoftwareFactoryFlows.CreateIssueToPrFlow();
        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(flow, initialBudgetUsd: 10.0m);

        state = engine.Step(flow, state, new BehaviorInput("triage.ready")).NextState;
        state = engine.Step(flow, state, new BehaviorInput("plan.submitted", AddedArtifacts: ["PLAN.md"])).NextState;
        state = engine.Step(flow, state, new BehaviorInput("gate.approved")).NextState;
        state = engine.Step(flow, state, new BehaviorInput("work.ok")).NextState;
        state = engine.Step(flow, state, new BehaviorInput("verify.pass")).NextState;

        await Assert.That(state.PassedGates).Contains("TaskVerifyGate");

        BehaviorStepResult<BehaviorState> revise = engine.Step(flow, state, new BehaviorInput("review.changes_requested"));
        await Assert.That(revise.WasRejected).IsFalse();
        await Assert.That(revise.NextState.ActiveLeaves.Any(static l => string.Equals(l.LeafId, "Implement", StringComparison.Ordinal))).IsTrue();
        await Assert.That(revise.NextState.PassedGates.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BehaviorTree_Validator_Approves_Factory_Flows()
    {
        BehaviorValidationReport report = BehaviorTreeValidator.Validate(SoftwareFactoryFlows.CreateIssueToPrFlow());
        await Assert.That(report.IsValid).IsTrue();
        await Assert.That(report.Problems).IsEmpty();
    }

    private static FakeProcessSessionScript CreateSuccessScript() => new()
    {
        ExitCode = 0,
        ExitReason = ProcessExitReason.Normal,
        ExitAfterInitialOutput = true,
    };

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
