using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class StageGatesTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task CommandStageGate_Passes_On_ExitCode_Zero_And_Captures_Warnings()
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
                FakeProcessSessionScript.Utf8("src/Widget.cs(12,5): warning CS8600: Converting null literal to non-nullable type."),
            ],
        });

        CommandStageGate gate = new("build", processHost, "dotnet", ["build", "--no-restore"], timeProvider: time);
        StageGateContext context = new()
        {
            WorkingDirectory = "/workspace/repo",
            SessionId = new SessionId("sess-cmd-pass"),
        };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);

        await Assert.That(verdict.GateName).IsEqualTo("build");
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(verdict.Findings.Count).IsEqualTo(1);
        await Assert.That(verdict.Findings[0].Check).IsEqualTo("CS8600");
        await Assert.That(verdict.Findings[0].Severity).IsEqualTo("warning");
        await Assert.That(verdict.Findings[0].Path).IsEqualTo("src/Widget.cs");
        await Assert.That(verdict.Findings[0].Line).IsEqualTo(12);
        await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);
        await Assert.That(processHost.LaunchRequests[0].Plan.ExecutablePath).IsEqualTo("dotnet");
        await Assert.That(processHost.LaunchRequests[0].Plan.Arguments).Contains("build");
    }

    [Test]
    public async Task CommandStageGate_Parses_MsBuild_Errors_Into_Findings_On_Failure()
    {
        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 1,
            ExitReason = ProcessExitReason.NonZeroExit,
            ExitAfterInitialOutput = true,
            InitialStdoutLines =
            [
                FakeProcessSessionScript.Utf8("src/OrderService.cs(42,17): error CS0103: The name 'total' does not exist in the current context"),
                FakeProcessSessionScript.Utf8("src/OrderService.cs(55,9): error MA0004: Use Task.ConfigureAwait(false)"),
            ],
            InitialStderrLines =
            [
                "MSBUILD : error MSB1009: Project file does not exist.",
            ],
        });

        CommandStageGate gate = new("task-verify", processHost, "dotnet", ["build", "App.csproj"], timeProvider: time);
        StageGateContext context = new() { WorkingDirectory = "/workspace/repo" };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Count).IsEqualTo(3);

        await Assert.That(verdict.Findings[0].Check).IsEqualTo("CS0103");
        await Assert.That(verdict.Findings[0].Severity).IsEqualTo("error");
        await Assert.That(verdict.Findings[0].Path).IsEqualTo("src/OrderService.cs");
        await Assert.That(verdict.Findings[0].Line).IsEqualTo(42);

        await Assert.That(verdict.Findings[1].Check).IsEqualTo("MA0004");
        await Assert.That(verdict.Findings[1].Line).IsEqualTo(55);

        await Assert.That(verdict.Findings[2].Check).IsEqualTo("MSB1009");
        await Assert.That(verdict.Findings[2].Path).IsEqualTo("MSBUILD");
    }

    [Test]
    public async Task CommandStageGate_Emits_Fallback_Exit_Finding_When_No_Diagnostics_Match()
    {
        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 2,
            ExitReason = ProcessExitReason.NonZeroExit,
            ExitAfterInitialOutput = true,
            StderrTail = "fatal crash in test host",
        });

        CommandStageGate gate = new("test", processHost, "dotnet", ["test"], timeProvider: time);
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace/repo" }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Count).IsEqualTo(1);
        await Assert.That(verdict.Findings[0].Check).IsEqualTo("command.exit");
        await Assert.That(verdict.Findings[0].Message).Contains("fatal crash in test host", StringComparison.Ordinal);
    }

    [Test]
    public async Task DiffRatchetStageGate_Blocks_ProtectedPaths_As_Terminal()
    {
        FakeTimeProvider time = new(BaseTime);
        DiffRatchetStageGate gate = new(
            protectedPaths: ["Directory.Build.*", ".github/workflows/**", "src/AgentSdk.Abstractions/**"],
            timeProvider: time);

        StageGateContext context = new()
        {
            WorkingDirectory = "/workspace/repo",
            ChangedPaths = ["src/Feature/Service.cs", "src/AgentSdk.Abstractions/Contracts.cs"],
        };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedTerminal);
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "diff.protected_path", StringComparison.Ordinal))).IsTrue();
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Path, "src/AgentSdk.Abstractions/Contracts.cs", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DiffRatchetStageGate_Blocks_Secrets_PragmaSuppressions_And_DeletedTests()
    {
        FakeTimeProvider time = new(BaseTime);
        DiffRatchetStageGate gate = new(timeProvider: time);

        const string diff = """
            diff --git a/src/Auth/TokenClient.cs b/src/Auth/TokenClient.cs
            --- a/src/Auth/TokenClient.cs
            +++ b/src/Auth/TokenClient.cs
            @@ -1,3 +1,7 @@
            +#pragma warning disable CS0168
            +[SuppressMessage("Usage", "CA1801")]
            +const string Header = "Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.synthetic";
            +const string FakeKey = "-----BEGIN RSA PRIVATE KEY-----";
            diff --git a/tests/Auth/TokenClientTests.cs b/tests/Auth/TokenClientTests.cs
            deleted file mode 100644
            --- a/tests/Auth/TokenClientTests.cs
            +++ /dev/null
            """;

        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            CandidateDiffText = diff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        HashSet<string> checks = new(verdict.Findings.Select(static f => f.Check), StringComparer.Ordinal);
        await Assert.That(checks).Contains("diff.pragma_disable");
        await Assert.That(checks).Contains("diff.suppress_message");
        await Assert.That(checks).Contains("diff.secret_bearer_token");
        await Assert.That(checks).Contains("diff.secret_private_key");
        await Assert.That(checks).Contains("diff.deleted_test");
    }

    [Test]
    public async Task DiffRatchetStageGate_Passes_Clean_Diff_And_NetZero_Suppression_Move()
    {
        FakeTimeProvider time = new(BaseTime);
        DiffRatchetStageGate gate = new(
            protectedPaths: ["Directory.Build.*"],
            timeProvider: time);

        const string diff = """
            diff --git a/src/App/Calculator.cs b/src/App/Calculator.cs
            --- a/src/App/Calculator.cs
            +++ b/src/App/Calculator.cs
            @@ -1,3 +1,4 @@
            -#pragma warning disable CS0168
             public sealed class Calculator
             {
            +#pragma warning disable CS0168
                 public int Add(int a, int b) => a + b;
            """;

        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            ChangedPaths = ["src/App/Calculator.cs"],
            CandidateDiffText = diff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(verdict.Findings.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ArtifactSchemaStageGate_Validates_Required_Artifacts_And_Schema_Rules()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryArtifactStore store = new(time);
        const string scope = "run-art-1";

        ArtifactSchemaStageGate gate = CreatePlanArtifactGate(time);

        // Missing store/scope fails closed as FailedTerminal.
        GateVerdict missingStoreVerdict = await gate.EvaluateAsync(new StageGateContext { WorkingDirectory = "/workspace/repo" }).ConfigureAwait(false);
        await Assert.That(missingStoreVerdict.Status).IsEqualTo(GateStatus.FailedTerminal);

        // Missing required artifacts fail retryable.
        StageGateContext context = new() { WorkingDirectory = "/workspace/repo", ArtifactStore = store, ArtifactScope = scope };
        GateVerdict missingArtifactsVerdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(missingArtifactsVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(missingArtifactsVerdict.Findings.Count).IsEqualTo(2);
        await Assert.That(missingArtifactsVerdict.Findings.All(static f => string.Equals(f.Check, "artifact.missing", StringComparison.Ordinal))).IsTrue();

        // Invalid schema payload reports granular schema findings.
        await store.WriteAsync(scope, "BRIEF.md", "text/markdown", "# Brief").ConfigureAwait(false);
        await store.WriteAsync(scope, "PLAN.json", "application/json", """{"title":"hi","risk":"extreme","estimatedHours":0,"tasks":[{}]}""").ConfigureAwait(false);

        GateVerdict invalidSchemaVerdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(invalidSchemaVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        HashSet<string> checks = new(invalidSchemaVerdict.Findings.Select(static f => f.Check), StringComparer.Ordinal);
        await Assert.That(checks).Contains("artifact.schema_min_length");
        await Assert.That(checks).Contains("artifact.schema_enum");
        await Assert.That(checks).Contains("artifact.schema_minimum");
        await Assert.That(checks).Contains("artifact.schema_required");

        // Valid artifacts pass cleanly (even without optional NOTES.md).
        await store.WriteAsync(scope, "PLAN.json", "application/json", """{"title":"Add caching","risk":"low","estimatedHours":2,"tasks":[{"id":"t1"}]}""").ConfigureAwait(false);
        GateVerdict passVerdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(passVerdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(passVerdict.Findings.Count).IsEqualTo(0);
    }

    private static ArtifactSchemaStageGate CreatePlanArtifactGate(TimeProvider time)
    {
        const string schema = """
            {
              "type": "object",
              "required": ["title", "tasks", "estimatedHours", "risk"],
              "properties": {
                "title": { "type": "string", "minLength": 5 },
                "risk": { "type": "string", "enum": ["low", "medium", "high"] },
                "estimatedHours": { "type": "number", "minimum": 1 },
                "tasks": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "required": ["id"],
                    "properties": { "id": { "type": "string" } }
                  }
                }
              }
            }
            """;

        return new ArtifactSchemaStageGate(
            "plan-gate",
            [
                new ArtifactSchemaRule { ArtifactName = "BRIEF.md", Required = true },
                new ArtifactSchemaRule { ArtifactName = "PLAN.json", Required = true, JsonSchema = schema },
                new ArtifactSchemaRule { ArtifactName = "NOTES.md", Required = false },
            ],
            time);
    }

    [Test]
    public async Task CrossModelReviewStageGate_FailsClosed_When_ReviewerProvider_Equals_BuilderProvider_Or_Missing()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            FakeProcessHost processHost = new(time);
            DirectAgentClient client = CreateReviewClient(tempRoot, processHost, time);
            try
            {
                CrossModelReviewStageGate gate = new("cross-review", client, AgentProviderId.Claude, timeProvider: time);

                GateVerdict sameModelVerdict = await gate.EvaluateAsync(new StageGateContext
                {
                    WorkingDirectory = tempRoot,
                    BuilderProvider = AgentProviderId.Claude,
                    CandidateDiffText = "+// change",
                }).ConfigureAwait(false);

                await Assert.That(sameModelVerdict.Status).IsEqualTo(GateStatus.FailedTerminal);
                await Assert.That(sameModelVerdict.Findings[0].Check).IsEqualTo("review.independence");
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(0);

                GateVerdict missingBuilderVerdict = await gate.EvaluateAsync(new StageGateContext
                {
                    WorkingDirectory = tempRoot,
                    BuilderProvider = null,
                    CandidateDiffText = "+// change",
                }).ConfigureAwait(false);

                await Assert.That(missingBuilderVerdict.Status).IsEqualTo(GateStatus.FailedTerminal);
                await Assert.That(missingBuilderVerdict.Findings[0].Check).IsEqualTo("review.independence");
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(0);
            }
            finally
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task CrossModelReviewStageGate_Passes_When_CrossModel_Approves_And_Retries_When_Rejected()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemoryArtifactStore store = new(time);
            await store.WriteAsync("run-rev", "BRIEF.md", "text/markdown", "# Brief").ConfigureAwait(false);
            await store.WriteAsync("run-rev", "PLAN.md", "text/markdown", "# Plan").ConfigureAwait(false);

            // First call approves; second call rejects with an error finding.
            int callIndex = 0;
            FakeProcessHost? phRef = null;
            phRef = new FakeProcessHost(time, _ =>
            {
                int idx = Interlocked.Increment(ref callIndex);
                string payload = idx == 1
                    ? """{"approved":true,"summary":"Clean implementation.","findings":[]}"""
                    : """{"approved":false,"summary":"Missing null guard.","findings":[{"check":"review.null","severity":"error","path":"src/Foo.cs","line":9,"message":"Check arg"}]}""";
                return CreateAcpReviewScript($"vendor-agy-rev-{idx}", payload, phRef!);
            });

            DirectAgentClient client = CreateReviewClient(tempRoot, phRef, time);
            try
            {
                CrossModelReviewStageGate gate = new("cross-review", client, AgentProviderId.Antigravity, timeProvider: time);
                StageGateContext context = new()
                {
                    WorkingDirectory = tempRoot,
                    BuilderProvider = AgentProviderId.Claude,
                    ArtifactStore = store,
                    ArtifactScope = "run-rev",
                    CandidateDiffText = "diff --git a/src/Foo.cs b/src/Foo.cs\n+// ok",
                };

                GateVerdict approved = await gate.EvaluateAsync(context).ConfigureAwait(false);
                await Assert.That(approved.Status).IsEqualTo(GateStatus.Passed);
                await Assert.That(approved.Summary).IsEqualTo("Clean implementation.");

                GateVerdict rejected = await gate.EvaluateAsync(context).ConfigureAwait(false);
                await Assert.That(rejected.Status).IsEqualTo(GateStatus.FailedRetryable);
                await Assert.That(rejected.Findings.Count).IsEqualTo(1);
                await Assert.That(rejected.Findings[0].Check).IsEqualTo("review.null");
                await Assert.That(rejected.Findings[0].Line).IsEqualTo(9);
                await Assert.That(phRef.LaunchRequests.Count).IsEqualTo(2);
            }
            finally
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task HumanApprovalStageGate_Covers_All_Four_Modes()
    {
        FakeTimeProvider time = new(BaseTime);
        StageGateContext smallContext = new()
        {
            WorkingDirectory = "/workspace/repo",
            ChangedPaths = ["src/Ui/Button.cs"],
            CandidateDiffText = "+// small edit\n-// old line",
        };

        // AlwaysAsk
        HumanApprovalStageGate alwaysAsk = new("ship-always", HumanApprovalMode.AlwaysAsk, timeProvider: time);
        GateVerdict alwaysAskVerdict = await alwaysAsk.EvaluateAsync(smallContext).ConfigureAwait(false);
        await Assert.That(alwaysAskVerdict.Status).IsEqualTo(GateStatus.AwaitingHuman);
        await Assert.That(alwaysAskVerdict.Findings[0].Check).IsEqualTo("human.approval_required");

        // AutoApprove
        HumanApprovalStageGate autoApprove = new("ship-auto", HumanApprovalMode.AutoApprove, timeProvider: time);
        GateVerdict autoVerdict = await autoApprove.EvaluateAsync(smallContext).ConfigureAwait(false);
        await Assert.That(autoVerdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(autoVerdict.Findings.Count).IsEqualTo(0);

        // UndoWindow
        RiskTriggerPolicy undoPolicy = new() { UndoWindowDuration = TimeSpan.FromSeconds(90) };
        HumanApprovalStageGate undoGate = new("ship-undo", HumanApprovalMode.UndoWindow, undoPolicy, time);
        GateVerdict undoVerdict = await undoGate.EvaluateAsync(smallContext).ConfigureAwait(false);
        await Assert.That(undoVerdict.Status).IsEqualTo(GateStatus.AwaitingHuman);
        await Assert.That(undoVerdict.Findings[0].Check).IsEqualTo("human.undo_window");
        DateTimeOffset expectedRelease = BaseTime + TimeSpan.FromSeconds(90);
        await Assert.That(undoVerdict.Summary).Contains(expectedRelease.ToString("O"), StringComparison.Ordinal);

        // AskOnRiskTrigger (below thresholds -> Passed; above thresholds/risky path -> AwaitingHuman)
        RiskTriggerPolicy riskPolicy = new()
        {
            MaxChangedFiles = 2,
            MaxChangedLines = 4,
            RiskyPathGlobs = ["infra/**", "src/Security/**"],
        };
        HumanApprovalStageGate riskGate = new("ship-risk", HumanApprovalMode.AskOnRiskTrigger, riskPolicy, time);

        GateVerdict safeVerdict = await riskGate.EvaluateAsync(smallContext).ConfigureAwait(false);
        await Assert.That(safeVerdict.Status).IsEqualTo(GateStatus.Passed);

        StageGateContext riskyContext = new()
        {
            WorkingDirectory = "/workspace/repo",
            ChangedPaths = ["src/A.cs", "src/B.cs", "infra/deploy.yaml"],
            CandidateDiffText = "+1\n+2\n+3\n+4\n+5",
        };
        GateVerdict riskyVerdict = await riskGate.EvaluateAsync(riskyContext).ConfigureAwait(false);
        await Assert.That(riskyVerdict.Status).IsEqualTo(GateStatus.AwaitingHuman);
        HashSet<string> checks = new(riskyVerdict.Findings.Select(static f => f.Check), StringComparer.Ordinal);
        await Assert.That(checks).Contains("risk.file_count");
        await Assert.That(checks).Contains("risk.line_count");
        await Assert.That(checks).Contains("risk.path");
    }

    [Test]
    public async Task ArtifactSchemaStageGate_Validates_Draft202012_Defs_AdditionalProperties_OneOf_And_Pattern()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "code": { "type": "string", "pattern": "^[A-Z]{2}-[0-9]+$" }
              },
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "code": { "$ref": "#/$defs/code" },
                "choice": {
                  "oneOf": [
                    { "type": "string" },
                    { "type": "integer" }
                  ]
                }
              }
            }
            """;

        FakeTimeProvider time = new(BaseTime);
        InMemoryArtifactStore store = new(time);
        const string scope = "run-draft-2020-12";
        ArtifactSchemaStageGate gate = new(
            "draft-gate",
            [new ArtifactSchemaRule { ArtifactName = "PAYLOAD.json", Required = true, JsonSchema = schema }],
            time);
        StageGateContext context = new()
        {
            WorkingDirectory = "/workspace/repo",
            ArtifactStore = store,
            ArtifactScope = scope,
        };

        await store.WriteAsync(scope, "PAYLOAD.json", "application/json", """{"code":"AB-12","choice":3}""").ConfigureAwait(false);
        GateVerdict validVerdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(validVerdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(validVerdict.Findings.Count).IsEqualTo(0);

        await store.WriteAsync(scope, "PAYLOAD.json", "application/json", """{"code":"bad","choice":true,"extra":1}""").ConfigureAwait(false);
        GateVerdict invalidVerdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(invalidVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        HashSet<string> checks = new(invalidVerdict.Findings.Select(static f => f.Check), StringComparer.Ordinal);
        await Assert.That(checks).Contains("artifact.schema_pattern");
        await Assert.That(checks).Contains("artifact.schema_one_of");
        await Assert.That(checks).Contains("artifact.schema_additional_properties");
    }

    [Test]
    public async Task CrossModelReviewStageGate_Exports_Valid_Draft202012_ReviewVerdict_Schema()
    {
        FakeTimeProvider time = new(BaseTime);
        CapturingAgentClient client = new();
        CrossModelReviewStageGate reviewGate = new("cross-review", client, AgentProviderId.Antigravity, timeProvider: time);

        GateVerdict reviewVerdict = await reviewGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            BuilderProvider = AgentProviderId.Claude,
            CandidateDiffText = "+// ok",
        }).ConfigureAwait(false);

        await Assert.That(reviewVerdict.Status).IsEqualTo(GateStatus.Passed);
        string? exportedSchema = client.CapturedOutputJsonSchema;
        await Assert.That(string.IsNullOrWhiteSpace(exportedSchema)).IsFalse();

        InMemoryArtifactStore store = new(time);
        const string scope = "run-review-schema";
        ArtifactSchemaStageGate schemaGate = new(
            "verdict-schema",
            [new ArtifactSchemaRule { ArtifactName = "verdict.json", Required = true, JsonSchema = exportedSchema }],
            time);
        StageGateContext schemaContext = new()
        {
            WorkingDirectory = "/workspace/repo",
            ArtifactStore = store,
            ArtifactScope = scope,
        };

        await store.WriteAsync(
            scope,
            "verdict.json",
            "application/json",
            """{"approved":true,"summary":"Looks good.","findings":[{"check":"review.style","severity":"warning","path":"src/A.cs","line":4,"message":"Minor nit"}]}""")
            .ConfigureAwait(false);
        GateVerdict validVerdict = await schemaGate.EvaluateAsync(schemaContext).ConfigureAwait(false);
        await Assert.That(validVerdict.Status).IsEqualTo(GateStatus.Passed);

        await store.WriteAsync(scope, "verdict.json", "application/json", """{"summary":"missing approved"}""").ConfigureAwait(false);
        GateVerdict invalidVerdict = await schemaGate.EvaluateAsync(schemaContext).ConfigureAwait(false);
        await Assert.That(invalidVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(invalidVerdict.Findings.Any(static f => string.Equals(f.Check, "artifact.schema_required", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task HumanApprovalStageGate_Discovers_Quoted_Git_Paths_And_Counts_Changed_Lines()
    {
        FakeTimeProvider time = new(BaseTime);
        RiskTriggerPolicy policy = new()
        {
            MaxChangedFiles = 5,
            MaxChangedLines = 2,
            RiskyPathGlobs = ["src/Security Tools/**"],
        };
        HumanApprovalStageGate gate = new("ship-quoted", HumanApprovalMode.AskOnRiskTrigger, policy, time);

        const string diff = """
            diff --git "a/src/Security Tools/Auth Gate.cs" "b/src/Security Tools/Auth Gate.cs"
            --- "a/src/Security Tools/Auth Gate.cs"
            +++ "b/src/Security Tools/Auth Gate.cs"
            @@ -1,2 +1,4 @@
             public sealed class AuthGate
            -{
            +{
            +    public bool IsEnabled => true;
            +    public string Name => "default";
            """;

        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            CandidateDiffText = diff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.AwaitingHuman);
        await Assert.That(verdict.Findings.Any(static f =>
            string.Equals(f.Check, "risk.path", StringComparison.Ordinal)
            && string.Equals(f.Path, "src/Security Tools/Auth Gate.cs", StringComparison.Ordinal))).IsTrue();
        await Assert.That(verdict.Findings.Any(static f =>
            string.Equals(f.Check, "risk.line_count", StringComparison.Ordinal)
            && f.Message.Contains("4 line(s)", StringComparison.Ordinal))).IsTrue();
    }

    private sealed class CapturingAgentClient : IAgentClient
    {
        public string? CapturedOutputJsonSchema { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default)
        {
            CapturedOutputJsonSchema = request.Session.OutputJsonSchema;
            TurnResult turn = new()
            {
                SessionId = new SessionId("cap-1"),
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

    private static DirectAgentClient CreateReviewClient(
        string tempRoot,
        FakeProcessHost processHost,
        FakeTimeProvider time)
    {
        string binDir = Path.Combine(tempRoot, "bin");
        string claudeExe = CreateExecutable(Path.Combine(binDir, "claude"));
        string agyExe = CreateExecutable(Path.Combine(binDir, "agy"));

        InMemoryCapabilityRegistry registry = new();
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "pr-reviewer",
            Version = "1.0.0",
            DisplayName = "PR Reviewer",
            Description = "Independent read-only reviewer.",
            SystemPrompt = "Review code.",
            Model = new ModelIntent(ModelTier.FrontierReasoning),
            Tools = new ToolPolicySpec { ReadOnlyWorkspace = true, Allowed = [ToolCapability.FileRead] },
        });

        return new DirectAgentClient(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            ProcessHost = processHost,
            Drivers =
            [
                new ClaudeHarnessDriver(claudeExe, time),
                new AntigravityHarnessDriver(agyExe, time),
            ],
            SessionStateRootDirectory = Path.Combine(tempRoot, "sessions"),
            TimeProvider = time,
        });
    }

    private static FakeProcessSessionScript CreateAcpReviewScript(
        string vendorSessionId,
        string verdictJson,
        FakeProcessHost processHost) => new()
        {
            ExitAfterInitialOutput = false,
            StdinResponder = (line, ct) =>
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("method"u8, out JsonElement methodProp) ||
                    !doc.RootElement.TryGetProperty("id"u8, out JsonElement idProp))
                {
                    return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
                }

                string method = methodProp.GetString()!;
                string idRaw = idProp.GetRawText();

                string? chunkJson = string.Equals(method, "session/prompt", StringComparison.Ordinal)
                    ? BuildAcpMessageChunkJson(vendorSessionId, verdictJson)
                    : null;

                ReadOnlyMemory<byte>[] immediate = method switch
                {
                    "initialize" => [FakeProcessSessionScript.Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"result\":{\"protocolVersion\":1,\"agentInfo\":{\"name\":\"fake-agy\",\"version\":\"1.0\"},\"agentCapabilities\":{\"loadSession\":true,\"sessionCapabilities\":{\"resume\":{},\"fork\":{},\"close\":{}}}}}")],
                    "session/new" or "session/load" or "session/resume" =>
                        [FakeProcessSessionScript.Utf8($$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"sessionId":"{{{vendorSessionId}}}"}}""")],
                    "session/prompt" =>
                    [
                        FakeProcessSessionScript.Utf8(chunkJson!),
                    FakeProcessSessionScript.Utf8($$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"stopReason":"end_turn"}}"""),
                    ],
                    _ => [],
                };

                if (immediate.Length > 0)
                {
                    _ = EnqueueDelayedKeepAliveAsync(processHost, ct);
                }

                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(immediate);
            },
        };

    private static string BuildAcpMessageChunkJson(string vendorSessionId, string text)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc"u8, "2.0"u8);
            w.WriteString("method"u8, "session/update"u8);
            w.WritePropertyName("params"u8);
            w.WriteStartObject();
            w.WriteString("sessionId"u8, vendorSessionId);
            w.WritePropertyName("update"u8);
            w.WriteStartObject();
            w.WriteString("sessionUpdate"u8, "agent_message_chunk"u8);
            w.WritePropertyName("content"u8);
            w.WriteStartObject();
            w.WriteString("type"u8, "text"u8);
            w.WriteString("text"u8, text);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task EnqueueDelayedKeepAliveAsync(FakeProcessHost processHost, CancellationToken ct)
    {
        try
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        IReadOnlyList<ScriptedProcessHandle> handles = processHost.LaunchedHandles;
        if (handles.Count > 0 && !handles[^1].IsDisposed)
        {
            handles[^1].EnqueueStdoutLine(" ");
        }
    }

    private static string CreateExecutable(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, "#!/bin/sh\nexit 0\n", Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return filePath;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-gates-{Guid.NewGuid():N}");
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
            // Best-effort temp cleanup.
        }
    }
}
