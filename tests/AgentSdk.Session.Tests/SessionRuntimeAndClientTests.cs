using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionRuntimeAndClientTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Warm_MultiTurn_Reuses_Single_Spawned_Process()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateClaudeScript("vendor-warm-1", "ok", inputTokens: 100, cacheReadTokens: 80));
            InMemorySessionStore store = new();

            SessionRuntime runtime = CreateClaudeRuntime(tempRoot, "sess-warm", driver, processHost, store, time);
            try
            {
                TurnResult t1 = await runtime.SendAsync("Turn 1").ConfigureAwait(false);
                TurnResult t2 = await runtime.SendAsync("Turn 2").ConfigureAwait(false);

                await Assert.That(t1.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(t2.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);
                await Assert.That(runtime.CurrentSnapshot.CompletedTurns).IsEqualTo(2);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WarmIdle);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Idle_Sleep_Timer_Exits_Process_Cleanly_With_FakeTimeProvider()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateClaudeScript("vendor-idle-1", "done", inputTokens: 50, cacheReadTokens: 0));
            InMemorySessionStore store = new();

            SessionRuntime runtime = CreateClaudeRuntime(
                tempRoot,
                "sess-idle",
                driver,
                processHost,
                store,
                time,
                idleSleepTimeout: TimeSpan.FromMinutes(2));
            try
            {
                TurnResult t1 = await runtime.SendAsync("Hello").ConfigureAwait(false);
                await Assert.That(t1.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WarmIdle);

                time.Advance(TimeSpan.FromMinutes(2));

                await WaitUntilAsync(
                    () => runtime.CurrentSnapshot.State == SessionState.AsleepIdle,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await Assert.That(runtime.CurrentSnapshot.SleepReason).IsEqualTo("idle");
                await Assert.That(processHost.LaunchedHandles[0].IsDisposed).IsTrue();
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Yield_And_Hibernate_Via_Real_Loopback_Mcp_AskHuman_And_Resume_On_Resolution()
    {
        string tempRoot = CreateTempDirectory();
        WorkerMcpServer mcpServer = new();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            string workspace = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workspace);

            using HttpClient mcpClient = new();
            FakeProcessHost processHost = CreateYieldingProcessHost(time, mcpClient);
            DirectAgentClient client = CreateYieldClient(tempRoot, claudeExe, mcpServer, processHost, time);

            try
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    SessionId = new SessionId("sess-yield-1"),
                    Agent = "deployer",
                    WorkingDirectory = workspace,
                }).ConfigureAwait(false);

                TurnResult turn1 = await session.SendAsync("Deploy now").ConfigureAwait(false);
                await Assert.That(turn1.Outcome).IsEqualTo(TurnOutcome.Yielded);
                await Assert.That(turn1.PendingInteractions.Count).IsEqualTo(1);

                await WaitUntilAsync(
                    () => session.CurrentSnapshot.State == SessionState.AsleepIdle && processHost.LaunchedHandles[0].IsDisposed,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await Assert.That(session.CurrentSnapshot.SleepReason).IsEqualTo("yield");

                await session.ResolveInteractionAsync(new InteractionResolution
                {
                    InteractionId = turn1.PendingInteractions[0].InteractionId,
                    Outcome = "answered",
                    OptionId = "yes",
                    ResolvedBy = "operator",
                }).ConfigureAwait(false);

                await WaitUntilAsync(
                    () => processHost.LaunchRequests.Count == 2 && session.CurrentSnapshot.CompletedTurns == 2,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                IReadOnlyList<string> resumeArgs = processHost.LaunchRequests[1].Plan.Arguments;
                await Assert.That(resumeArgs).Contains("--resume");
                await Assert.That(resumeArgs).Contains("vendor-yield-1");
                await Assert.That(session.CurrentSnapshot.PendingInteractions.Count).IsEqualTo(0);
            }
            finally
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await mcpServer.DisposeAsync().ConfigureAwait(false);
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static FakeProcessHost CreateYieldingProcessHost(FakeTimeProvider time, HttpClient mcpClient)
    {
        int launchCount = 0;
        Uri? capturedWorkerMcpUri = null;
        FakeProcessHost? processHost = null;

        processHost = new FakeProcessHost(time, request =>
        {
            int currentLaunch = Interlocked.Increment(ref launchCount);
            if (currentLaunch == 1)
            {
                capturedWorkerMcpUri = ExtractWorkerMcpUriFromPlan(request.Plan);
            }

            return new FakeProcessSessionScript
            {
                ExitAfterInitialOutput = false,
                StdinResponder = (line, ct) => RespondForYieldTurnAsync(
                    processHost!, line, currentLaunch, capturedWorkerMcpUri, mcpClient, ct),
            };
        });

        return processHost;
    }

    private static ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>> RespondForYieldTurnAsync(
        FakeProcessHost processHost,
        ReadOnlyMemory<byte> line,
        int currentLaunch,
        Uri? workerMcpUri,
        HttpClient mcpClient,
        CancellationToken ct)
    {
        using JsonDocument doc = JsonDocument.Parse(line);
        string type = doc.RootElement.GetProperty("type").GetString()!;

        if (string.Equals(type, "control_request", StringComparison.Ordinal))
        {
            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
                [FakeProcessSessionScript.Utf8("""{"type":"system","subtype":"init","session_id":"vendor-yield-1","model":"claude-test","claude_code_version":"1.0"}""")]);
        }

        if (!string.Equals(type, "user", StringComparison.Ordinal))
        {
            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        }

        if (currentLaunch == 1)
        {
            // Simulate a real subprocess: stdin write returns immediately, then the subprocess
            // invokes WorkerMcpServer over HTTP asynchronously and writes tool_result + result to stdout.
            _ = Task.Run(async () =>
            {
                ScriptedProcessHandle handle = processHost.LaunchedHandles[currentLaunch - 1];
                string mcpCall = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ask_human","arguments":{"question":"Ship release?"}}}""";
                using StringContent content = new(mcpCall, Encoding.UTF8, "application/json");
                using HttpResponseMessage resp = await mcpClient.PostAsync(workerMcpUri!, content, CancellationToken.None).ConfigureAwait(false);
                string respBody = await resp.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
                using JsonDocument mcpDoc = JsonDocument.Parse(respBody);
                string toolText = mcpDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

                handle.EnqueueStdoutLine(BuildClaudeToolResultFrame("tu-ask-1", toolText));
                handle.EnqueueStdoutLine(BuildClaudeResultFrame("Yielding for human.", inputTokens: 100, cacheReadTokens: 0));
            }, ct);

            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        }

        return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
        [
            FakeProcessSessionScript.Utf8(BuildClaudeAssistantFrame("Resumed and shipped.")),
            FakeProcessSessionScript.Utf8(BuildClaudeResultFrame("Resumed and shipped.", inputTokens: 100, cacheReadTokens: 90)),
        ]);
    }

    private static DirectAgentClient CreateYieldClient(
        string tempRoot,
        string claudeExe,
        WorkerMcpServer mcpServer,
        FakeProcessHost processHost,
        FakeTimeProvider time)
    {
        InMemoryCapabilityRegistry registry = new();
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "deployer",
            Version = "1.0.0",
            DisplayName = "Deployer",
            Description = "Deploys services.",
            SystemPrompt = "Ask before deploying.",
            Model = new ModelIntent(ModelTier.BalancedCoding, PreferredProvider: AgentProviderId.Claude),
            SdkToolPacks = [WorkerMcpServer.HumanGatesPack, WorkerMcpServer.ArtifactsPack],
            Tools = new ToolPolicySpec { Allowed = [ToolCapability.McpAccess] },
        });

        return new DirectAgentClient(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            McpServer = mcpServer,
            ProcessHost = processHost,
            Drivers = [new ClaudeHarnessDriver(claudeExe, time)],
            SessionStateRootDirectory = Path.Combine(tempRoot, "sessions"),
            TimeProvider = time,
        });
    }

    [Test]
    public async Task ForkAsync_While_Parent_AsleepIdle_Does_Not_Wake_Parent()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateClaudeScript("vendor-parent-1", "ok", inputTokens: 100, cacheReadTokens: 80));
            InMemorySessionStore store = new();

            SessionRuntime parent = CreateClaudeRuntime(tempRoot, "sess-parent", driver, processHost, store, time);
            try
            {
                _ = await parent.SendAsync("Initial").ConfigureAwait(false);
                await parent.SleepAsync().ConfigureAwait(false);

                await Assert.That(parent.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);

                IAgentSession child = await parent.ForkAsync(new SessionForkOptions
                {
                    ChildSessionId = new SessionId("sess-child"),
                    BranchName = "experiment",
                }).ConfigureAwait(false);

                try
                {
                    // Zero parent wake on fork.
                    await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);
                    await Assert.That(parent.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
                    await Assert.That(child.CurrentSnapshot.ParentSessionId).IsEqualTo(parent.Id);

                    _ = await child.SendAsync("Branch prompt").ConfigureAwait(false);
                    await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(2);
                    await Assert.That(processHost.LaunchRequests[1].SessionId).IsEqualTo(new SessionId("sess-child"));
                    await Assert.That(processHost.LaunchRequests[1].Plan.Arguments).Contains("--fork-session");
                    await Assert.That(processHost.LaunchRequests[1].Plan.Arguments).Contains("vendor-parent-1");
                    await Assert.That(parent.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
                }
                finally
                {
                    await child.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await parent.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Idempotent_SendKey_Skips_Duplicate_Execution()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            int promptCount = 0;

            FakeProcessHost processHost = new(time, _ => new FakeProcessSessionScript
            {
                ExitAfterInitialOutput = false,
                StdinResponder = (line, ct) =>
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    if (string.Equals(type, "control_request", StringComparison.Ordinal))
                    {
                        return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
                            [FakeProcessSessionScript.Utf8("""{"type":"system","subtype":"init","session_id":"vendor-idem-1"}""")]);
                    }

                    if (string.Equals(type, "user", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref promptCount);
                        return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
                        [
                            FakeProcessSessionScript.Utf8(BuildClaudeAssistantFrame("once")),
                            FakeProcessSessionScript.Utf8(BuildClaudeResultFrame("once", inputTokens: 10, cacheReadTokens: 0)),
                        ]);
                    }

                    return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
                },
            });

            InMemorySessionStore store = new();
            SessionRuntime runtime = CreateClaudeRuntime(tempRoot, "sess-idem", driver, processHost, store, time);
            try
            {
                SendOptions opts = new() { IdempotencyKey = "idem-123" };
                TurnResult r1 = await runtime.SendAsync("Do work", opts).ConfigureAwait(false);
                TurnResult r2 = await runtime.SendAsync("Do work", opts).ConfigureAwait(false);

                await Assert.That(promptCount).IsEqualTo(1);
                await Assert.That(r1.TurnId).IsEqualTo(r2.TurnId);
                await Assert.That(r2.ResponseText).IsEqualTo("once");
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task CacheMiss_Warning_Notice_Emitted_When_Resumed_Turn_Has_Zero_CacheReadRatio()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateClaudeScript("vendor-cache-1", "cold", inputTokens: 200, cacheReadTokens: 0));
            InMemorySessionStore store = new();

            SessionRuntime runtime = CreateClaudeRuntime(tempRoot, "sess-cache", driver, processHost, store, time);
            try
            {
                _ = await runtime.SendAsync("Turn 1").ConfigureAwait(false);
                await runtime.SleepAsync().ConfigureAwait(false);

                // Next turn resumes with prior history and CacheReadTokens == 0 -> cache.miss_on_resume warning.
                _ = await runtime.SendAsync("Turn 2 resumed").ConfigureAwait(false);

                IReadOnlyList<AgentEvent> events = await store
                    .ReadRangeAsync(runtime.Id, afterSequence: 0, maxCount: 200)
                    .ConfigureAwait(false);

                NoticeEvent? notice = events.OfType<NoticeEvent>()
                    .FirstOrDefault(static n => string.Equals(n.Code, "cache.miss_on_resume", StringComparison.Ordinal));
                await Assert.That(notice).IsNotNull();
                await Assert.That(notice!.Level).IsEqualTo("warning");
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task DirectAgentClient_Switches_Providers_Across_Claude_Antigravity_And_Grok_With_One_Field()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string workspace = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workspace);

            FakeProcessHost? phRef = null;
            phRef = new FakeProcessHost(time, request =>
            {
                string exeName = Path.GetFileName(request.Plan.ExecutablePath);
                if (string.Equals(exeName, "claude", StringComparison.Ordinal))
                {
                    return CreateClaudeScript("vendor-c", "claude-ok", inputTokens: 10, cacheReadTokens: 0);
                }

                return CreateAcpScript($"vendor-{exeName}", $"{exeName}-ok", phRef!);
            });
            FakeProcessHost processHost = phRef;

            DirectAgentClient client = CreateMultiProviderClient(tempRoot, processHost, time);
            try
            {
                AgentProviderId[] providers = [AgentProviderId.Claude, AgentProviderId.Antigravity, AgentProviderId.Grok];
                foreach (AgentProviderId provider in providers)
                {
                    AgentRunResult run = await client.RunAsync(new AgentRunRequest
                    {
                        Session = new AgentSessionOptions
                        {
                            Agent = "portable",
                            WorkingDirectory = workspace,
                            ProviderOverride = provider,
                        },
                        Prompt = "Hello",
                        CloseAfterRun = true,
                    }).ConfigureAwait(false);

                    await Assert.That(run.FinalSnapshot.Provider).IsEqualTo(provider);
                    await Assert.That(run.Turn.Outcome).IsEqualTo(TurnOutcome.Success);
                }

                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(3);
                await Assert.That(processHost.LaunchRequests[0].Plan.Arguments).Contains("--input-format");
                await Assert.That(processHost.LaunchRequests[1].Plan.Arguments).Contains("acp");
                await Assert.That(processHost.LaunchRequests[2].Plan.Arguments).Contains("stdio");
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

    private static DirectAgentClient CreateMultiProviderClient(
        string tempRoot,
        FakeProcessHost processHost,
        FakeTimeProvider time)
    {
        string binDir = Path.Combine(tempRoot, "bin");
        string claudeExe = CreateExecutable(Path.Combine(binDir, "claude"));
        string agyExe = CreateExecutable(Path.Combine(binDir, "agy"));
        string grokExe = CreateExecutable(Path.Combine(binDir, "grok"));

        InMemoryCapabilityRegistry registry = new();
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "portable",
            Version = "1.0.0",
            DisplayName = "Portable Agent",
            Description = "Runs on any provider.",
            SystemPrompt = "Say hello.",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
        });

        return new DirectAgentClient(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            ProcessHost = processHost,
            Drivers =
            [
                new ClaudeHarnessDriver(claudeExe, time),
                new AntigravityHarnessDriver(agyExe, time),
                new GrokHarnessDriver(grokExe, time),
            ],
            SessionStateRootDirectory = Path.Combine(tempRoot, "sessions"),
            TimeProvider = time,
        });
    }

    private static SessionRuntime CreateClaudeRuntime(
        string tempRoot,
        string sessionId,
        ClaudeHarnessDriver driver,
        FakeProcessHost processHost,
        InMemorySessionStore store,
        FakeTimeProvider time,
        TimeSpan? idleSleepTimeout = null)
    {
        string workDir = Path.Combine(tempRoot, "workspace");
        Directory.CreateDirectory(workDir);
        string sessionRoot = Path.Combine(tempRoot, "sessions", sessionId);

        SessionSnapshot initial = new()
        {
            SessionId = new SessionId(sessionId),
            Provider = AgentProviderId.Claude,
            State = SessionState.AsleepIdle,
            UpdatedAtUtc = time.GetUtcNow(),
        };

        return new SessionRuntime(new SessionRuntimeOptions
        {
            InitialSnapshot = initial,
            Driver = driver,
            ProcessHost = processHost,
            Journal = store,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(new ToolPolicySpec(), workDir),
            WorkingDirectory = workDir,
            ConfigDirectory = Path.Combine(sessionRoot, "config"),
            TempDirectory = Path.Combine(sessionRoot, "tmp"),
            SystemPromptSnapshot = "Test system prompt.",
            InitialStartMode = StartMode.New,
            IdleSleepTimeout = idleSleepTimeout,
            TimeProvider = time,
            SessionStateRootDirectory = Path.Combine(tempRoot, "sessions"),
        });
    }

    private static FakeProcessSessionScript CreateClaudeScript(
        string vendorSessionId,
        string replyText,
        int inputTokens,
        int cacheReadTokens) => new()
        {
            ExitAfterInitialOutput = false,
            StdinResponder = (line, ct) =>
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                string type = doc.RootElement.GetProperty("type").GetString()!;

                if (string.Equals(type, "control_request", StringComparison.Ordinal))
                {
                    string init = $$"""{"type":"system","subtype":"init","session_id":"{{vendorSessionId}}","model":"claude-test","claude_code_version":"1.0"}""";
                    return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([FakeProcessSessionScript.Utf8(init)]);
                }

                if (string.Equals(type, "user", StringComparison.Ordinal))
                {
                    return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
                    [
                        FakeProcessSessionScript.Utf8(BuildClaudeAssistantFrame(replyText)),
                    FakeProcessSessionScript.Utf8(BuildClaudeResultFrame(replyText, inputTokens, cacheReadTokens)),
                    ]);
                }

                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
            },
        };

    private static FakeProcessSessionScript CreateAcpScript(
        string vendorSessionId,
        string replyText,
        FakeProcessHost processHost) => new()
        {
            ExitAfterInitialOutput = false,
            StdinResponder = (line, ct) =>
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("method", out JsonElement methodProp) ||
                    !doc.RootElement.TryGetProperty("id", out JsonElement idProp))
                {
                    return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
                }

                string method = methodProp.GetString()!;
                string idRaw = idProp.GetRawText();

                ReadOnlyMemory<byte>[] immediate = method switch
                {
                    "initialize" => [FakeProcessSessionScript.Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"result\":{\"protocolVersion\":1,\"agentInfo\":{\"name\":\"fake\",\"version\":\"1.0\"},\"agentCapabilities\":{\"loadSession\":true,\"sessionCapabilities\":{\"resume\":{},\"fork\":{},\"close\":{}}}}}")],
                    "session/new" or "session/load" or "session/resume" or "session/fork" or "_x.ai/session/fork" =>
                        [FakeProcessSessionScript.Utf8($$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"sessionId":"{{{vendorSessionId}}}"}}""")],
                    "session/prompt" =>
                    [
                        FakeProcessSessionScript.Utf8("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"" + vendorSessionId + "\",\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"" + replyText + "\"}}}}"),
                    FakeProcessSessionScript.Utf8($$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"stopReason":"end_turn"}}"""),
                    ],
                    _ => [],
                };

                if (immediate.Length > 0)
                {
                    // Enqueue a delayed blank line so AcpHarnessConnectionBase.OnLineAsync re-checks
                    // _initializeTask/_sessionOpenTask/_activePromptTask.IsCompleted after the
                    // RunContinuationsAsynchronously thread-pool hop in JsonRpcConnection.SendRequestAsync.
                    _ = EnqueueDelayedKeepAliveAsync(processHost, ct);
                }

                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(immediate);
            },
        };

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

    private static string BuildClaudeAssistantFrame(string text)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "assistant");
            w.WritePropertyName("message");
            w.WriteStartObject();
            w.WriteString("id", "msg-1");
            w.WriteString("model", "claude-test");
            w.WritePropertyName("content");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildClaudeToolResultFrame(string toolUseId, string text)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "user");
            w.WritePropertyName("message");
            w.WriteStartObject();
            w.WritePropertyName("content");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "tool_result");
            w.WriteString("tool_use_id", toolUseId);
            w.WriteString("content", text);
            w.WriteBoolean("is_error", false);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildClaudeResultFrame(string text, int inputTokens, int cacheReadTokens)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "result");
            w.WriteString("subtype", "success");
            w.WriteString("result", text);
            w.WriteString("stop_reason", "end_turn");
            w.WriteNumber("duration_ms", 12);
            w.WriteNumber("total_cost_usd", 0.01);
            w.WritePropertyName("usage");
            w.WriteStartObject();
            w.WriteNumber("input_tokens", inputTokens);
            w.WriteNumber("output_tokens", 20);
            w.WriteNumber("cache_read_input_tokens", cacheReadTokens);
            w.WriteNumber("cache_creation_input_tokens", 0);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static Uri ExtractWorkerMcpUriFromPlan(AgentLaunchPlan plan)
    {
        foreach (KeyValuePair<string, ReadOnlyMemory<byte>> file in plan.PreLaunchFiles)
        {
            if (file.Key.EndsWith("mcp-config.json", StringComparison.Ordinal))
            {
                using JsonDocument doc = JsonDocument.Parse(file.Value);
                string url = doc.RootElement
                    .GetProperty("mcpServers")
                    .GetProperty("agentsdk-worker")
                    .GetProperty("url")
                    .GetString()!;
                return new Uri(url, UriKind.Absolute);
            }
        }

        throw new InvalidOperationException("mcp-config.json was not found in PreLaunchFiles.");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        CancellationTokenSource cts = new(timeout);
        try
        {
            while (!predicate())
            {
                cts.Token.ThrowIfCancellationRequested();
                await Task.Delay(10, cts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            cts.Dispose();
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
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-sess-{Guid.NewGuid():N}");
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
