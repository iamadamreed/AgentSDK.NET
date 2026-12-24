using System.Diagnostics;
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
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class InMemorySoftwareFactoryIntegrationTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task EndToEnd_IssueToPr_Pipeline_With_DI_WarmRetry_CrossModelParallelReview_And_SessionFoldReplay()
    {
        Stopwatch sw = Stopwatch.StartNew();
        string tempRoot = CreateTempDirectory();
        try
        {
            string workspace = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workspace);

            FakeTimeProvider time = new(BaseTime);
            int verifyAttempts = 0;
            FakeProcessHost? phRef = null;
            phRef = new FakeProcessHost(time, request => CreateScriptForRequest(request, () => Interlocked.Increment(ref verifyAttempts), phRef!));

            ServiceProvider sp = BuildFactoryServiceProvider(tempRoot, time, phRef);
            await using (sp.ConfigureAwait(false))
            {
                await Assert.That(sp.GetServices<IHarnessDriver>().Count()).IsEqualTo(3);

                await ExecuteAndVerifyPipelineAsync(sp, phRef, time, workspace).ConfigureAwait(false);
                sw.Stop();
                await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static ServiceProvider BuildFactoryServiceProvider(
        string tempRoot,
        FakeTimeProvider time,
        FakeProcessHost processHost)
    {
        string binDir = Path.Combine(tempRoot, "bin");
        string claudeExe = CreateExecutable(Path.Combine(binDir, "claude"));
        string agyExe = CreateExecutable(Path.Combine(binDir, "agy"));
        string grokExe = CreateExecutable(Path.Combine(binDir, "grok"));

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IProcessHost>(processHost);
        services.AddAgentSdk(options =>
        {
            options.RegisterLocalProcessHost = false;
            options.SessionStateRootDirectory = Path.Combine(tempRoot, "sessions");
            options.ConfigureCapabilities = RegisterFactoryAgents;
        });
        services.AddHarnessDriver(sp => new ClaudeHarnessDriver(claudeExe, sp.GetRequiredService<TimeProvider>()));
        services.AddHarnessDriver(sp => new AntigravityHarnessDriver(agyExe, sp.GetRequiredService<TimeProvider>()));
        services.AddHarnessDriver(sp => new GrokHarnessDriver(grokExe, sp.GetRequiredService<TimeProvider>()));

        return services.BuildServiceProvider();
    }

    private static async Task ExecuteAndVerifyPipelineAsync(
        ServiceProvider sp,
        FakeProcessHost processHost,
        FakeTimeProvider time,
        string workspace)
    {
        IStatechartEngine engine = sp.GetRequiredService<IStatechartEngine>();
        IAgentClient client = sp.GetRequiredService<IAgentClient>();
        IArtifactStore artifacts = sp.GetRequiredService<IArtifactStore>();
        ISessionJournal journal = sp.GetRequiredService<ISessionJournal>();
        ISessionRegistry registry = sp.GetRequiredService<ISessionRegistry>();
        _ = sp.GetRequiredService<IAgentGovernor>();
        _ = sp.GetRequiredService<IRunTreeCoordinator>();
        _ = sp.GetRequiredService<IWorkQueue>();

        MachineDefinition machine = SoftwareFactoryMachines.CreateIssueToPrMachine();
        MachineState state = engine.CreateInitialState(machine, initialBudgetUsd: 10.0m);
        RunId runId = new("run-e2e-1");
        const string scope = "run-e2e-1";

        (state, SessionSnapshot intakeSnap, SessionSnapshot planSnap) = await RunIntakeAndPlanAsync(
            engine, machine, state, client, artifacts, time, runId, scope, workspace).ConfigureAwait(false);

        (state, SessionSnapshot coderSnap) = await RunImplementAndVerifyWithWarmRetryAsync(
            engine, machine, state, client, processHost, time, runId, workspace).ConfigureAwait(false);

        (state, SessionSnapshot securitySnap) = await RunParallelCrossModelReviewAsync(
            engine, machine, state, client, artifacts, time, runId, scope, workspace).ConfigureAwait(false);

        SessionSnapshot shipSnap = await RunShipGateAndReleaseAsync(
            engine, machine, state, client, time, runId, workspace).ConfigureAwait(false);

        await VerifySessionFoldReplayAsync(
            journal,
            registry,
            [intakeSnap, planSnap, coderSnap, securitySnap, shipSnap]).ConfigureAwait(false);
    }

    private static async Task<(MachineState State, SessionSnapshot IntakeSnap, SessionSnapshot PlanSnap)> RunIntakeAndPlanAsync(
        IStatechartEngine engine,
        MachineDefinition machine,
        MachineState state,
        IAgentClient client,
        IArtifactStore artifacts,
        TimeProvider time,
        RunId runId,
        string scope,
        string workspace)
    {
        AgentRunResult intakeRun = await client.RunAsync(new AgentRunRequest
        {
            Session = new AgentSessionOptions { RunId = runId, Agent = "triage-agent", WorkingDirectory = workspace },
            Prompt = "Triage issue #101.",
            CloseAfterRun = true,
        }).ConfigureAwait(false);
        await Assert.That(intakeRun.Turn.Outcome).IsEqualTo(TurnOutcome.Success);
        await artifacts.WriteAsync(scope, "BRIEF.md", "text/markdown", "# Issue #101\nAdd fast cache.").ConfigureAwait(false);

        state = engine.Step(machine, state, new MachineInput("triage.ready")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("Plan");

        AgentRunResult planRun = await client.RunAsync(new AgentRunRequest
        {
            Session = new AgentSessionOptions { RunId = runId, Agent = "planner-agent", WorkingDirectory = workspace },
            Prompt = "Create PLAN.md.",
            CloseAfterRun = true,
        }).ConfigureAwait(false);
        await Assert.That(planRun.Turn.Outcome).IsEqualTo(TurnOutcome.Success);
        await artifacts.WriteAsync(scope, "PLAN.md", "text/markdown", "# Plan\nImplement cache helper.").ConfigureAwait(false);
        await artifacts.WriteAsync(scope, "PLAN.json", "application/json", """{"summary":"Add cache helper"}""").ConfigureAwait(false);

        state = engine.Step(machine, state, new MachineInput("plan.submitted", AddedArtifacts: ["PLAN.md"])).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("PlanGate");

        ArtifactSchemaStageGate planGate = new(
            "PlanGate",
            [
                new ArtifactSchemaRule { ArtifactName = "BRIEF.md", Required = true },
                new ArtifactSchemaRule { ArtifactName = "PLAN.md", Required = true },
                new ArtifactSchemaRule { ArtifactName = "PLAN.json", Required = true, JsonSchema = """{"type":"object","required":["summary"]}""" },
            ],
            time);
        GateVerdict verdict = await planGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = workspace,
            ArtifactStore = artifacts,
            ArtifactScope = scope,
        }).ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.Passed);

        state = engine.Step(machine, state, new MachineInput("gate.approved")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("TaskImplement");
        return (state, intakeRun.FinalSnapshot, planRun.FinalSnapshot);
    }

    private static async Task<(MachineState State, SessionSnapshot CoderSnap)> RunImplementAndVerifyWithWarmRetryAsync(
        IStatechartEngine engine,
        MachineDefinition machine,
        MachineState state,
        IAgentClient client,
        FakeProcessHost processHost,
        TimeProvider time,
        RunId runId,
        string workspace)
    {
        IAgentSession coderSession = await client.CreateSessionAsync(new AgentSessionOptions
        {
            RunId = runId,
            Agent = "dotnet-expert",
            WorkingDirectory = workspace,
        }).ConfigureAwait(false);

        TurnResult implTurn1 = await coderSession.SendAsync("Implement cache helper.").ConfigureAwait(false);
        await Assert.That(implTurn1.Outcome).IsEqualTo(TurnOutcome.Success);

        state = engine.Step(machine, state, new MachineInput("work.ok")).NextState;
        CommandStageGate verifyGate = new("TaskVerifyGate", processHost, "dotnet", ["build", "--no-restore"], timeProvider: time);
        GateVerdict failVerdict = await verifyGate.EvaluateAsync(new StageGateContext { WorkingDirectory = workspace }).ConfigureAwait(false);
        await Assert.That(failVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(failVerdict.Findings[0].Check).IsEqualTo("CS0103");

        state = engine.Step(machine, state, new MachineInput("verify.fail")).NextState;
        await Assert.That(state.Context.RetryCounts["verify_retry"]).IsEqualTo(1);

        // Warm retry reuses the exact same coder session with a single process launch.
        TurnResult implTurn2 = await coderSession.SendAsync($"Fix {failVerdict.Findings[0].Check}: {failVerdict.Findings[0].Message}").ConfigureAwait(false);
        await Assert.That(implTurn2.Outcome).IsEqualTo(TurnOutcome.Success);
        await Assert.That(coderSession.CurrentSnapshot.CompletedTurns).IsEqualTo(2);
        await Assert.That(processHost.LaunchRequests.Count(r => r.SessionId == coderSession.Id)).IsEqualTo(1);
        await coderSession.CloseAsync().ConfigureAwait(false);

        state = engine.Step(machine, state, new MachineInput("work.ok")).NextState;
        GateVerdict passVerdict = await verifyGate.EvaluateAsync(new StageGateContext { WorkingDirectory = workspace }).ConfigureAwait(false);
        await Assert.That(passVerdict.Status).IsEqualTo(GateStatus.Passed);

        state = engine.Step(machine, state, new MachineInput("verify.pass")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("CodeReview");
        await Assert.That(state.ActiveLeafIds).Contains("SecurityAudit");
        return (state, coderSession.CurrentSnapshot);
    }

    private static async Task<(MachineState State, SessionSnapshot SecuritySnap)> RunParallelCrossModelReviewAsync(
        IStatechartEngine engine,
        MachineDefinition machine,
        MachineState state,
        IAgentClient client,
        IArtifactStore artifacts,
        TimeProvider time,
        RunId runId,
        string scope,
        string workspace)
    {
        const string cleanDiff = """
            diff --git a/src/Cache.cs b/src/Cache.cs
            --- a/src/Cache.cs
            +++ b/src/Cache.cs
            @@ -1,2 +1,5 @@
             public sealed class Cache
             {
            +    public string Get(string key) => key;
             }
            """;

        CrossModelReviewStageGate crossReviewGate = new("CodeReview", client, AgentProviderId.Antigravity, timeProvider: time);
        Task<GateVerdict> reviewTask = crossReviewGate.EvaluateAsync(new StageGateContext
        {
            RunId = runId,
            WorkingDirectory = workspace,
            BuilderProvider = AgentProviderId.Claude,
            ArtifactStore = artifacts,
            ArtifactScope = scope,
            CandidateDiffText = cleanDiff,
        });
        Task<AgentRunResult> securityTask = client.RunAsync(new AgentRunRequest
        {
            Session = new AgentSessionOptions
            {
                RunId = runId,
                Agent = "security-auditor",
                ProviderOverride = AgentProviderId.Grok,
                WorkingDirectory = workspace,
            },
            Prompt = "Audit diff for security issues.",
            CloseAfterRun = true,
        });

        await Task.WhenAll(reviewTask, securityTask).ConfigureAwait(false);
        await Assert.That((await reviewTask.ConfigureAwait(false)).Status).IsEqualTo(GateStatus.Passed);
        AgentRunResult securityRun = await securityTask.ConfigureAwait(false);
        await Assert.That(securityRun.Turn.Outcome).IsEqualTo(TurnOutcome.Success);
        await Assert.That(securityRun.FinalSnapshot.Provider).IsEqualTo(AgentProviderId.Grok);

        state = engine.Step(machine, state, new MachineInput("code_review.approved")).NextState;
        state = engine.Step(machine, state, new MachineInput("security_audit.approved")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("ShipGate");
        return (state, securityRun.FinalSnapshot);
    }

    private static async Task<SessionSnapshot> RunShipGateAndReleaseAsync(
        IStatechartEngine engine,
        MachineDefinition machine,
        MachineState state,
        IAgentClient client,
        TimeProvider time,
        RunId runId,
        string workspace)
    {
        const string cleanDiff = """
            diff --git a/src/Cache.cs b/src/Cache.cs
            --- a/src/Cache.cs
            +++ b/src/Cache.cs
            @@ -1,2 +1,5 @@
             public sealed class Cache
             {
            +    public string Get(string key) => key;
             }
            """;

        CompositeStageGate shipGate = new(
            "ShipGate",
            [
                new DiffRatchetStageGate("diff-ratchet", protectedPaths: ["Directory.Build.*"], timeProvider: time),
                new HumanApprovalStageGate("human-auto", HumanApprovalMode.AutoApprove, timeProvider: time),
            ],
            time);
        GateVerdict shipVerdict = await shipGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = workspace,
            ChangedPaths = ["src/Cache.cs"],
            CandidateDiffText = cleanDiff,
        }).ConfigureAwait(false);
        await Assert.That(shipVerdict.Status).IsEqualTo(GateStatus.Passed);

        state = engine.Step(machine, state, new MachineInput("gate.approved")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("Ship");

        AgentRunResult shipRun = await client.RunAsync(new AgentRunRequest
        {
            Session = new AgentSessionOptions { RunId = runId, Agent = "release-agent", WorkingDirectory = workspace },
            Prompt = "Open PR for issue #101.",
            CloseAfterRun = true,
        }).ConfigureAwait(false);
        await Assert.That(shipRun.Turn.Outcome).IsEqualTo(TurnOutcome.Success);

        state = engine.Step(machine, state, new MachineInput("pr.opened_or_merged")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("Done");
        await Assert.That(state.IsCompleted).IsTrue();
        return shipRun.FinalSnapshot;
    }

    private static async Task VerifySessionFoldReplayAsync(
        ISessionJournal journal,
        ISessionRegistry registry,
        IReadOnlyList<SessionSnapshot> liveSnapshots)
    {
        foreach (SessionSnapshot preCloseSnapshot in liveSnapshots)
        {
            IReadOnlyList<AgentEvent> events = await journal
                .ReadRangeAsync(preCloseSnapshot.SessionId, afterSequence: 0, maxCount: 1000)
                .ConfigureAwait(false);
            await Assert.That(events.Count).IsGreaterThan(0);

            SessionSnapshot? persisted = await registry.GetAsync(preCloseSnapshot.SessionId).ConfigureAwait(false);
            await Assert.That(persisted).IsNotNull();
            SessionSnapshot live = persisted!;

            SessionSnapshot initial = new()
            {
                SessionId = live.SessionId,
                Provider = live.Provider,
                RunId = live.RunId,
                AgentSlug = live.AgentSlug,
                ParentSessionId = live.ParentSessionId,
                AccountId = live.AccountId,
                Depth = live.Depth,
                State = SessionState.AsleepIdle,
            };

            // Full replay matches persisted post-close registry snapshot.
            SessionSnapshot replayed = SessionFold.Replay(initial, events);
            await AssertSnapshotEqualsAsync(replayed, live).ConfigureAwait(false);

            // Prefix replay up to preCloseSnapshot.LastSequence matches RunAsync.FinalSnapshot.
            SessionSnapshot prefixReplayed = SessionFold.Replay(
                initial,
                events.Where(e => e.Sequence <= preCloseSnapshot.LastSequence));
            await AssertSnapshotEqualsAsync(prefixReplayed, preCloseSnapshot).ConfigureAwait(false);
        }
    }

    private static async Task AssertSnapshotEqualsAsync(SessionSnapshot replayed, SessionSnapshot live)
    {
        await Assert.That(replayed.LastSequence).IsEqualTo(live.LastSequence);
        await Assert.That(replayed.State).IsEqualTo(live.State);
        await Assert.That(replayed.CompletedTurns).IsEqualTo(live.CompletedTurns);
        await Assert.That(replayed.VendorSessionId).IsEqualTo(live.VendorSessionId);
        await Assert.That(replayed.TotalInputTokens).IsEqualTo(live.TotalInputTokens);
        await Assert.That(replayed.TotalOutputTokens).IsEqualTo(live.TotalOutputTokens);
        await Assert.That(replayed.TotalCacheReadTokens).IsEqualTo(live.TotalCacheReadTokens);
        await Assert.That(replayed.TotalCacheWriteTokens).IsEqualTo(live.TotalCacheWriteTokens);
        await Assert.That(replayed.TotalSpentUsd).IsEqualTo(live.TotalSpentUsd);
        await Assert.That(replayed.LastDetail).IsEqualTo(live.LastDetail);
        await Assert.That(replayed.JournalEpoch).IsEqualTo(live.JournalEpoch);
        await Assert.That(replayed.AdmittedSendKeys.SetEquals(live.AdmittedSendKeys)).IsTrue();
    }

    private static void RegisterFactoryAgents(ICapabilityRegistry registry)
    {
        registry.RegisterAgent(CreateFactoryAgent("triage-agent", AgentProviderId.Claude, readOnly: true));
        registry.RegisterAgent(CreateFactoryAgent("planner-agent", AgentProviderId.Claude, readOnly: true));
        registry.RegisterAgent(CreateFactoryAgent("dotnet-expert", AgentProviderId.Claude, readOnly: false));
        registry.RegisterAgent(CreateFactoryAgent("pr-reviewer", AgentProviderId.Antigravity, readOnly: true));
        registry.RegisterAgent(CreateFactoryAgent("security-auditor", AgentProviderId.Grok, readOnly: true));
        registry.RegisterAgent(CreateFactoryAgent("release-agent", AgentProviderId.Claude, readOnly: false));
    }

    private static AgentPackage CreateFactoryAgent(string slug, AgentProviderId provider, bool readOnly) => new()
    {
        Slug = slug,
        Version = "1.0.0",
        DisplayName = slug,
        Description = slug,
        SystemPrompt = $"Act as {slug}.",
        Model = new ModelIntent(ModelTier.BalancedCoding, PreferredProvider: provider),
        Tools = new ToolPolicySpec
        {
            ReadOnlyWorkspace = readOnly,
            Allowed = readOnly
                ? [ToolCapability.FileRead, ToolCapability.FileSearch]
                : [ToolCapability.FileRead, ToolCapability.FileWrite, ToolCapability.ShellExec],
        },
    };

    private static FakeProcessSessionScript CreateScriptForRequest(
        ProcessLaunchRequest request,
        Func<int> nextVerifyAttempt,
        FakeProcessHost processHost)
    {
        string exeName = Path.GetFileName(request.Plan.ExecutablePath);
        if (string.Equals(exeName, "dotnet", StringComparison.Ordinal))
        {
            int attempt = nextVerifyAttempt();
            if (attempt == 1)
            {
                return new FakeProcessSessionScript
                {
                    ExitCode = 1,
                    ExitReason = ProcessExitReason.NonZeroExit,
                    ExitAfterInitialOutput = true,
                    InitialStdoutLines =
                    [
                        FakeProcessSessionScript.Utf8("src/Cache.cs(3,12): error CS0103: The name 'key' does not exist in the current context"),
                    ],
                };
            }

            return new FakeProcessSessionScript
            {
                ExitCode = 0,
                ExitReason = ProcessExitReason.Normal,
                ExitAfterInitialOutput = true,
            };
        }

        if (string.Equals(exeName, "claude", StringComparison.Ordinal))
        {
            return CreateClaudeScript($"vendor-claude-{request.SessionId.Value}");
        }

        if (string.Equals(exeName, "agy", StringComparison.Ordinal))
        {
            return CreateAcpScript(request.SessionId, $"vendor-agy-{request.SessionId.Value}", """{"approved":true,"summary":"Cross-model LGTM","findings":[]}""", processHost);
        }

        return CreateAcpScript(request.SessionId, $"vendor-grok-{request.SessionId.Value}", "Security audit passed.", processHost);
    }

    private static FakeProcessSessionScript CreateClaudeScript(string vendorSessionId) => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (line, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            string type = doc.RootElement.GetProperty("type"u8).GetString()!;
            if (string.Equals(type, "control_request", StringComparison.Ordinal))
            {
                string init = $$"""{"type":"system","subtype":"init","session_id":"{{vendorSessionId}}","model":"claude-test","claude_code_version":"1.0"}""";
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([FakeProcessSessionScript.Utf8(init)]);
            }

            if (string.Equals(type, "user", StringComparison.Ordinal))
            {
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
                [
                    FakeProcessSessionScript.Utf8(BuildClaudeAssistantFrame("ok")),
                    FakeProcessSessionScript.Utf8(BuildClaudeResultFrame("ok")),
                ]);
            }

            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        },
    };

    private static FakeProcessSessionScript CreateAcpScript(
        SessionId sessionId,
        string vendorSessionId,
        string replyText,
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

                ReadOnlyMemory<byte>[] immediate = method switch
                {
                    "initialize" => [FakeProcessSessionScript.Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"result\":{\"protocolVersion\":1,\"agentInfo\":{\"name\":\"fake\",\"version\":\"1.0\"},\"agentCapabilities\":{\"loadSession\":true,\"sessionCapabilities\":{\"resume\":{},\"fork\":{},\"close\":{}}}}}")],
                    "session/new" or "session/load" or "session/resume" =>
                        [FakeProcessSessionScript.Utf8($$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"sessionId":"{{{vendorSessionId}}}"}}""")],
                    "session/prompt" =>
                    [
                        FakeProcessSessionScript.Utf8(BuildAcpMessageChunkJson(vendorSessionId, replyText)),
                    FakeProcessSessionScript.Utf8($$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"stopReason":"end_turn"}}"""),
                    ],
                    _ => [],
                };

                if (immediate.Length > 0)
                {
                    _ = EnqueueDelayedKeepAliveAsync(processHost, sessionId, ct);
                }

                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(immediate);
            },
        };

    private static async Task EnqueueDelayedKeepAliveAsync(FakeProcessHost processHost, SessionId sessionId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        IReadOnlyList<ProcessLaunchRequest> requests = processHost.LaunchRequests;
        IReadOnlyList<ScriptedProcessHandle> handles = processHost.LaunchedHandles;
        int count = Math.Min(requests.Count, handles.Count);
        for (int i = count - 1; i >= 0; i--)
        {
            if (requests[i].SessionId == sessionId && !handles[i].IsDisposed)
            {
                handles[i].EnqueueStdoutLine(" ");
                return;
            }
        }
    }

    private static string BuildClaudeAssistantFrame(string text)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "assistant"u8);
            w.WritePropertyName("message"u8);
            w.WriteStartObject();
            w.WriteString("id"u8, "msg-1"u8);
            w.WriteString("model"u8, "claude-test"u8);
            w.WritePropertyName("content"u8);
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type"u8, "text"u8);
            w.WriteString("text"u8, text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildClaudeResultFrame(string text)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartObject();
            w.WriteString("type"u8, "result"u8);
            w.WriteString("subtype"u8, "success"u8);
            w.WriteString("result"u8, text);
            w.WriteString("stop_reason"u8, "end_turn"u8);
            w.WriteNumber("duration_ms"u8, 5);
            w.WriteNumber("total_cost_usd"u8, 0.01);
            w.WritePropertyName("usage"u8);
            w.WriteStartObject();
            w.WriteNumber("input_tokens"u8, 100);
            w.WriteNumber("output_tokens"u8, 20);
            w.WriteNumber("cache_read_input_tokens"u8, 80);
            w.WriteNumber("cache_creation_input_tokens"u8, 0);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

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
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-factory-{Guid.NewGuid():N}");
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
