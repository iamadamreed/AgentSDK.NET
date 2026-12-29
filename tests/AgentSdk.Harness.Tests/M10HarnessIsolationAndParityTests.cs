using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class M10HarnessIsolationAndParityTests
{
    private static readonly DateTimeOffset s_fixedNow = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // Claude M10.1 / M10.2
    // -------------------------------------------------------------------------

    [Test]
    public async Task Claude_Cumulative_TotalCostUsd_Emits_Per_Turn_Delta_And_Preserves_Cache_Buckets()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        TestLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("ONE"), "t-1").ConfigureAwait(false);
            const string result1 = """{"type":"result","subtype":"success","duration_ms":10,"stop_reason":"end_turn","terminal_reason":"completed","is_error":false,"total_cost_usd":0.00057459,"usage":{"input_tokens":2,"output_tokens":5,"cache_read_input_tokens":649,"cache_creation":{"ephemeral_5m_input_tokens":11,"ephemeral_1h_input_tokens":2827}}}""";
            IReadOnlyList<AgentEvent> events1 = await conn
                .OnLineAsync(1, Utf8(result1), time.GetUtcNow())
                .ConfigureAwait(false);
            UsageObservedEvent usage1 = events1.OfType<UsageObservedEvent>().Single();

            await conn.SendPromptAsync(PromptInput.FromText("TWO"), "t-2").ConfigureAwait(false);
            const string result2 = """{"type":"result","subtype":"success","duration_ms":12,"stop_reason":"end_turn","terminal_reason":"completed","is_error":false,"total_cost_usd":0.00062064,"usage":{"input_tokens":2,"output_tokens":5,"cache_read_input_tokens":3475,"cache_creation":{"ephemeral_5m_input_tokens":7,"ephemeral_1h_input_tokens":43}}}""";
            IReadOnlyList<AgentEvent> events2 = await conn
                .OnLineAsync(2, Utf8(result2), time.GetUtcNow())
                .ConfigureAwait(false);
            UsageObservedEvent usage2 = events2.OfType<UsageObservedEvent>().Single();

            // Non-monotonic cost frame clamps delta to 0 and never regresses watermark.
            await conn.SendPromptAsync(PromptInput.FromText("THREE"), "t-3").ConfigureAwait(false);
            const string result3 = """{"type":"result","subtype":"success","duration_ms":8,"stop_reason":"end_turn","is_error":false,"total_cost_usd":0.00050000,"usage":{"input_tokens":1,"output_tokens":1}}""";
            IReadOnlyList<AgentEvent> events3 = await conn
                .OnLineAsync(3, Utf8(result3), time.GetUtcNow())
                .ConfigureAwait(false);
            UsageObservedEvent usage3 = events3.OfType<UsageObservedEvent>().Single();

            await Assert.That(usage1.EstimatedCostUsd).IsEqualTo(0.00057459m);
            await Assert.That(usage1.CacheWrite5mTokens).IsEqualTo((ulong)11);
            await Assert.That(usage1.CacheWrite1hTokens).IsEqualTo((ulong)2827);
            await Assert.That(usage2.EstimatedCostUsd).IsEqualTo(0.00004605m);
            await Assert.That(usage2.CacheWrite5mTokens).IsEqualTo((ulong)7);
            await Assert.That(usage2.CacheWrite1hTokens).IsEqualTo((ulong)43);
            await Assert.That(usage3.EstimatedCostUsd).IsEqualTo(0m);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Claude_UpdatedInput_Is_Rechecked_Against_DisallowedTools()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        TestLineWriter stdin = new();
        HarnessStartSpec spec = env.CreateSpec(
            StartMode.New,
            disallowedTools: ["Bash(git push *)", "WebFetch"]);

        IHarnessConnection conn = await driver
            .OpenConnectionAsync(
                spec,
                stdin,
                new DelegatePermissionCallback((req, _) =>
                {
                    string modified = string.Equals(req.RequestId, "r-bad", StringComparison.Ordinal)
                        ? """{"command":"echo ok && git push origin main"}"""
                        : """{"command":"git pusher"}""";
                    return ValueTask.FromResult(new ToolPermissionDecision(true, ModifiedInputJson: modified));
                }))
            .ConfigureAwait(false);

        try
        {
            const string badReq = """{"type":"control_request","request_id":"r-bad","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"echo ok"}}}""";
            await conn.OnLineAsync(1, Utf8(badReq), time.GetUtcNow()).ConfigureAwait(false);

            const string safeReq = """{"type":"control_request","request_id":"r-safe","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"echo ok"}}}""";
            await conn.OnLineAsync(2, Utf8(safeReq), time.GetUtcNow()).ConfigureAwait(false);

            using JsonDocument badResp = JsonDocument.Parse(stdin.Frames[^2]);
            using JsonDocument safeResp = JsonDocument.Parse(stdin.Frames[^1]);
            string? badBehavior = badResp.RootElement.GetProperty("response").GetProperty("response").GetProperty("behavior").GetString();
            string? safeBehavior = safeResp.RootElement.GetProperty("response").GetProperty("response").GetProperty("behavior").GetString();

            await Assert.That(badBehavior).IsEqualTo("deny");
            await Assert.That(safeBehavior).IsEqualTo("allow");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Claude_TerminalReason_Aborted_Maps_To_Interrupted()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        TestLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("work"), "t-abort").ConfigureAwait(false);
            const string result = """{"type":"result","subtype":"error_during_execution","terminal_reason":"aborted_streaming","is_error":true,"duration_ms":5,"usage":{"input_tokens":1,"output_tokens":1}}""";
            IReadOnlyList<AgentEvent> events = await conn.OnLineAsync(1, Utf8(result), time.GetUtcNow()).ConfigureAwait(false);
            await Assert.That(events.OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.Interrupted);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Claude_Driver_Hardens_Isolation_Env_SettingSources_BackgroundDenies_And_Fd_ApiKey()
    {
        using TempEnv env = new();
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), new FakeTimeProvider(s_fixedNow));
        MaterializedBundle bundle = new(
            RootDirectory: env.Root,
            PluginDirectory: null,
            SkillBinDirectory: null,
            AgentsFilePath: null,
            McpConfigPath: null,
            ExtraEnvironment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR"] = "99",
                ["ANTHROPIC_PROFILE"] = "host-profile",
                ["ANTHROPIC_CONFIG_DIR"] = "/host/config",
            });

        AccountAuthMaterial fdApiKey = new()
        {
            Provider = AgentProviderId.Claude,
            AccountId = new AccountId("k-fd"),
            Kind = AccountAuthKind.ApiKey,
            SecretBytes = Encoding.UTF8.GetBytes("synthetic-key"),
            PreferFileDescriptor = true,
        };

        HarnessStartSpec disabledSpec = env.CreateSpec(
            StartMode.New,
            bundle: bundle,
            auth: fdApiKey,
            disableBackgroundTasks: true,
            disallowedTools: ["Bash"]);
        AgentLaunchPlan disabledPlan = driver.PlanLaunch(disabledSpec);

        await Assert.That(disabledPlan.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]).IsEqualTo("1");
        await Assert.That(disabledPlan.Environment.ContainsKey("CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR")).IsFalse();
        await Assert.That(disabledPlan.Environment.ContainsKey("ANTHROPIC_PROFILE")).IsFalse();
        await Assert.That(disabledPlan.Environment.ContainsKey("ANTHROPIC_CONFIG_DIR")).IsFalse();
        await Assert.That(HasFlagPair(disabledPlan.Arguments, "--setting-sources", "")).IsTrue();
        await Assert.That(disabledPlan.Arguments.Contains("--session-mirror", StringComparer.Ordinal)).IsFalse();
        await Assert.That(disabledPlan.Credentials[0].TargetEnvVar).IsEqualTo("CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR");
        await Assert.That(disabledPlan.Credentials[0].Mode).IsEqualTo(CredentialDeliveryMode.FileDescriptor);
        await Assert.That(disabledPlan.Credentials[0].FallbackValueEnvVar).IsEqualTo("ANTHROPIC_API_KEY");

        string? disallowedValue = GetFlagValue(disabledPlan.Arguments, "--disallowedTools");
        await Assert.That(disallowedValue).IsEqualTo("Bash,CronCreate,CronDelete,CronList,Monitor,PushNotification,RemoteTrigger,ScheduleWakeup");

        AccountAuthMaterial envApiKey = fdApiKey with { PreferFileDescriptor = false };
        AgentLaunchPlan envKeyPlan = driver.PlanLaunch(env.CreateSpec(StartMode.New, auth: envApiKey, disableBackgroundTasks: false, disallowedTools: ["Bash"]));
        await Assert.That(envKeyPlan.Credentials[0].TargetEnvVar).IsEqualTo("ANTHROPIC_API_KEY");
        await Assert.That(envKeyPlan.Credentials[0].Mode).IsEqualTo(CredentialDeliveryMode.EnvironmentValue);
        await Assert.That(GetFlagValue(envKeyPlan.Arguments, "--disallowedTools")).IsEqualTo("Bash");

        // Bare-mode guard must reject CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR.
        await Assert.That(() => ClaudeHarnessDriver.ValidateBareModeAuthCompatibility(
                ["-p", "--bare"],
                new Dictionary<string, string>(StringComparer.Ordinal),
                disabledPlan.Credentials))
            .Throws<InvalidOperationException>();
    }

    // -------------------------------------------------------------------------
    // Grok M10.1 / M10.2
    // -------------------------------------------------------------------------

    [Test]
    public async Task Grok_Fork_Calls_SessionLoad_Before_Ready_And_Prompt_Flush()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        GrokHarnessDriver driver = new(env.CreateFakeExe("grok"), time);
        TestLineWriter stdin = new();
        HarnessStartSpec forkSpec = env.CreateSpec(StartMode.Fork, sourceVendorSessionId: "src-g-1");

        IHarnessConnection conn = await driver
            .OpenConnectionAsync(forkSpec, stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            long initId = ReadId(stdin.Frames[0]);
            await conn.OnLineAsync(1, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + initId + ",\"result\":{\"protocolVersion\":1,\"agentCapabilities\":{\"loadSession\":true,\"sessionCapabilities\":{\"resume\":{}}}}}"), time.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(ReadMethod(stdin.Frames[^1])).IsEqualTo("_x.ai/session/fork");
            long forkId = ReadId(stdin.Frames[^1]);

            await conn.SendPromptAsync(PromptInput.FromText("after-fork"), "pf-1").ConfigureAwait(false);
            int beforeForkResp = stdin.Frames.Count;

            IReadOnlyList<AgentEvent> afterFork = await conn
                .OnLineAsync(2, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + forkId + ",\"result\":{\"newSessionId\":\"fork-g-2\",\"chatMessagesCopied\":6}}"), time.GetUtcNow())
                .ConfigureAwait(false);

            // Must NOT transition to ready or send session/prompt until session/load completes.
            await Assert.That(afterFork.OfType<AgentProcessEvent>().Count()).IsEqualTo(0);
            await Assert.That(stdin.Frames.Count).IsEqualTo(beforeForkResp + 1);
            await Assert.That(ReadMethod(stdin.Frames[^1])).IsEqualTo("session/load");
            using (JsonDocument loadReq = JsonDocument.Parse(stdin.Frames[^1]))
            {
                await Assert.That(loadReq.RootElement.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("fork-g-2");
                await Assert.That(loadReq.RootElement.GetProperty("params").GetProperty("cwd").GetString()).IsEqualTo(forkSpec.WorkingDirectory);
            }

            long loadId = ReadId(stdin.Frames[^1]);
            IReadOnlyList<AgentEvent> afterLoad = await conn
                .OnLineAsync(3, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + loadId + ",\"result\":{}}"), time.GetUtcNow())
                .ConfigureAwait(false);

            await Assert.That(afterLoad.OfType<AgentProcessEvent>().Single().Phase).IsEqualTo("ready");
            await Assert.That(ReadMethod(stdin.Frames[^1])).IsEqualTo("session/prompt");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Grok_Usage_Converts_CostUsdTicks_To_Usd_Without_Double_Counting_ReasoningTokens()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        GrokHarnessDriver driver = new(env.CreateFakeExe("grok"), time);
        TestLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            long initId = ReadId(stdin.Frames[0]);
            await conn.OnLineAsync(1, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + initId + ",\"result\":{\"protocolVersion\":1,\"agentCapabilities\":{\"loadSession\":true}}}"), time.GetUtcNow()).ConfigureAwait(false);
            long openId = ReadId(stdin.Frames[^1]);
            await conn.OnLineAsync(2, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + openId + ",\"result\":{\"sessionId\":\"grok-s1\"}}"), time.GetUtcNow()).ConfigureAwait(false);

            await conn.SendPromptAsync(PromptInput.FromText("hi"), "u-1").ConfigureAwait(false);
            long promptId = ReadId(stdin.Frames[^1]);
            const string usageJson = """{"stopReason":"end_turn","_meta":{"usage":{"inputTokens":14621,"outputTokens":35,"reasoningTokens":33,"cachedReadTokens":2176,"cacheCreationTokens":0,"costUsdTicks":261880000}}}""";
            IReadOnlyList<AgentEvent> events = await conn
                .OnLineAsync(3, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + promptId + ",\"result\":" + usageJson + "}"), time.GetUtcNow())
                .ConfigureAwait(false);

            UsageObservedEvent usage = events.OfType<UsageObservedEvent>().Single();
            await Assert.That(usage.EstimatedCostUsd).IsEqualTo(0.026188m);
            await Assert.That(usage.OutputTokens).IsEqualTo((ulong)35);
            await Assert.That(usage.InputTokens).IsEqualTo((ulong)14621);
            await Assert.That(usage.CacheReadTokens).IsEqualTo((ulong)2176);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Grok_Driver_Places_TopLevel_Flags_Before_Agent_And_NoLeader_After_Agent()
    {
        using TempEnv env = new();
        GrokHarnessDriver driver = new(env.CreateFakeExe("grok"), new FakeTimeProvider(s_fixedNow));
        MaterializedBundle bundle = new(
            RootDirectory: env.Root,
            PluginDirectory: Path.Combine(env.Root, "plugin"),
            SkillBinDirectory: null,
            AgentsFilePath: null,
            McpConfigPath: null,
            ExtraEnvironment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AGENTSDK_GROK_RULES"] = "Be terse.",
            });

        HarnessStartSpec spec = env.CreateSpec(
            StartMode.New,
            bundle: bundle,
            systemPromptSnapshot: "Custom Grok prompt",
            model: "grok-4.5",
            effort: ReasoningEffort.Low);
        AgentLaunchPlan plan = driver.PlanLaunch(spec);
        List<string> args = [.. plan.Arguments];

        int agentIdx = args.IndexOf("agent");
        int stdioIdx = args.IndexOf("stdio");
        int noPlanIdx = args.IndexOf("--no-plan");
        int noSubagentsIdx = args.IndexOf("--no-subagents");
        int sysPromptIdx = args.IndexOf("--system-prompt-file");
        int rulesIdx = args.IndexOf("--rules");
        int noLeaderIdx = args.IndexOf("--no-leader");

        await Assert.That(noPlanIdx).IsGreaterThanOrEqualTo(0).And.IsLessThan(agentIdx);
        await Assert.That(noSubagentsIdx).IsGreaterThanOrEqualTo(0).And.IsLessThan(agentIdx);
        await Assert.That(sysPromptIdx).IsGreaterThanOrEqualTo(0).And.IsLessThan(agentIdx);
        await Assert.That(rulesIdx).IsGreaterThanOrEqualTo(0).And.IsLessThan(agentIdx);
        await Assert.That(noLeaderIdx).IsGreaterThan(agentIdx).And.IsLessThan(stdioIdx);
        await Assert.That(args[rulesIdx + 1]).IsEqualTo("Be terse.");
        await Assert.That(plan.PreLaunchFiles.ContainsKey(args[sysPromptIdx + 1])).IsTrue();
    }

    // -------------------------------------------------------------------------
    // Antigravity M10.2
    // -------------------------------------------------------------------------

    [Test]
    [Arguments(StartMode.Resume)]
    [Arguments(StartMode.Fork)]
    public async Task Antigravity_Does_Not_Send_SystemPrompt_Append_On_Resume_Or_Fork(StartMode mode)
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        AntigravityHarnessDriver driver = new(env.CreateFakeExe("agy"), time);
        TestLineWriter stdin = new();
        HarnessStartSpec spec = env.CreateSpec(
            mode,
            sourceVendorSessionId: mode == StartMode.Fork ? "src-agy" : null,
            systemPromptSnapshot: "Static instruction");

        IHarnessConnection conn = await driver
            .OpenConnectionAsync(spec, stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            long initId = ReadId(stdin.Frames[0]);
            await conn.OnLineAsync(1, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + initId + ",\"result\":{\"protocolVersion\":1,\"agentCapabilities\":{\"sessionCapabilities\":{\"resume\":{},\"fork\":{}}}}}"), time.GetUtcNow()).ConfigureAwait(false);

            using JsonDocument openReq = JsonDocument.Parse(stdin.Frames[^1]);
            await Assert.That(openReq.RootElement.GetProperty("params").TryGetProperty("_meta", out _)).IsFalse();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Antigravity_TurnUsage_Does_Not_DoubleCount_ThoughtTokens_Into_OutputTokens()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_fixedNow);
        AntigravityHarnessDriver driver = new(env.CreateFakeExe("agy"), time);
        TestLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            long initId = ReadId(stdin.Frames[0]);
            await conn.OnLineAsync(1, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + initId + ",\"result\":{\"protocolVersion\":1,\"agentCapabilities\":{\"sessionCapabilities\":{\"resume\":{},\"fork\":{}}}}}"), time.GetUtcNow()).ConfigureAwait(false);
            long openId = ReadId(stdin.Frames[^1]);
            await conn.OnLineAsync(2, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + openId + ",\"result\":{\"sessionId\":\"agy-s1\"}}"), time.GetUtcNow()).ConfigureAwait(false);

            await conn.SendPromptAsync(PromptInput.FromText("hi"), "u-agy").ConfigureAwait(false);
            long promptId = ReadId(stdin.Frames[^1]);
            const string resp = """{"stopReason":"end_turn","_meta":{"antigravity":{"turnUsage":{"inputTokens":12034,"outputTokens":58,"thoughtTokens":47,"cachedReadTokens":0,"cachedWriteTokens":0,"totalTokens":12092}}}}""";
            IReadOnlyList<AgentEvent> events = await conn
                .OnLineAsync(3, Utf8("{\"jsonrpc\":\"2.0\",\"id\":" + promptId + ",\"result\":" + resp + "}"), time.GetUtcNow())
                .ConfigureAwait(false);

            UsageObservedEvent usage = events.OfType<UsageObservedEvent>().Single();
            await Assert.That(usage.InputTokens).IsEqualTo((ulong)12034);
            await Assert.That(usage.OutputTokens).IsEqualTo((ulong)58);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    // -------------------------------------------------------------------------
    // Cross-ConfigDirectory fork staging helpers
    // -------------------------------------------------------------------------

    [Test]
    public async Task StageForkSessionFiles_Copies_Minimal_Session_State_Across_ConfigDirectories()
    {
        using TempEnv env = new();
        string sourceCfg = Path.Combine(env.Root, "src-cfg");
        string targetCfg = Path.Combine(env.Root, "dst-cfg");
        const string vendorId = "sess-abc-123";

        // Claude transcript + unrelated session (must not be copied).
        string claudeProject = Path.Combine(sourceCfg, "claude", "projects", "encoded-cwd");
        Directory.CreateDirectory(claudeProject);
        await File.WriteAllTextAsync(Path.Combine(claudeProject, $"{vendorId}.jsonl"), "{}\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(claudeProject, "other.jsonl"), "{}\n").ConfigureAwait(false);
        ClaudeHarnessDriver.StageForkSessionFiles(sourceCfg, targetCfg, vendorId);
        await Assert.That(File.Exists(Path.Combine(targetCfg, "claude", "projects", "encoded-cwd", $"{vendorId}.jsonl"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(targetCfg, "claude", "projects", "encoded-cwd", "other.jsonl"))).IsFalse();

        // Grok session directory (skipping .lock files).
        string grokSessionDir = Path.Combine(sourceCfg, "grok-home", "sessions", "encoded-cwd", vendorId);
        Directory.CreateDirectory(grokSessionDir);
        await File.WriteAllTextAsync(Path.Combine(grokSessionDir, "chat_history.jsonl"), "{}\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(grokSessionDir, "summary.json.lock"), "").ConfigureAwait(false);
        GrokHarnessDriver.StageForkSessionFiles(sourceCfg, targetCfg, vendorId);
        await Assert.That(File.Exists(Path.Combine(targetCfg, "grok-home", "sessions", "encoded-cwd", vendorId, "chat_history.jsonl"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(targetCfg, "grok-home", "sessions", "encoded-cwd", vendorId, "summary.json.lock"))).IsFalse();

        // Antigravity conversation database.
        string agyConvDir = Path.Combine(sourceCfg, "home", ".gemini", "antigravity-cli", "conversations");
        Directory.CreateDirectory(agyConvDir);
        await File.WriteAllTextAsync(Path.Combine(agyConvDir, $"{vendorId}.db"), "db-bytes").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(agyConvDir, "other.db"), "other").ConfigureAwait(false);
        AntigravityHarnessDriver.StageForkSessionFiles(sourceCfg, targetCfg, vendorId);
        await Assert.That(File.Exists(Path.Combine(targetCfg, "home", ".gemini", "antigravity-cli", "conversations", $"{vendorId}.db"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(targetCfg, "home", ".gemini", "antigravity-cli", "conversations", "other.db"))).IsFalse();
    }

    private static DelegatePermissionCallback AllowAll() =>
        new((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true)));

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static long ReadId(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private static string? ReadMethod(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.TryGetProperty("method", out JsonElement m) ? m.GetString() : null;
    }

    private static bool HasFlagPair(IReadOnlyList<string> args, string flag, string value)
    {
        string? actual = GetFlagValue(args, flag);
        return string.Equals(actual, value, StringComparison.Ordinal);
    }

    private static string? GetFlagValue(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private sealed class TempEnv : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-{Guid.NewGuid():N}");

        public TempEnv() => Directory.CreateDirectory(Root);

        public string CreateFakeExe(string name)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, "#!/bin/sh\nexit 0\n", Encoding.UTF8);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return path;
        }

        public HarnessStartSpec CreateSpec(
            StartMode mode,
            string? sourceVendorSessionId = null,
            MaterializedBundle? bundle = null,
            AccountAuthMaterial? auth = null,
            bool disableBackgroundTasks = true,
            IReadOnlyList<string>? disallowedTools = null,
            string systemPromptSnapshot = "system prompt",
            string? model = null,
            ReasoningEffort? effort = null)
        {
            string work = Path.Combine(Root, "work");
            string cfg = Path.Combine(Root, "cfg");
            string tmp = Path.Combine(Root, "tmp");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(cfg);
            Directory.CreateDirectory(tmp);

            return new HarnessStartSpec
            {
                SessionId = new SessionId("m10-session"),
                VendorSessionId = "vendor-m10",
                SourceVendorSessionId = sourceVendorSessionId,
                Mode = mode,
                AgentEpoch = 1,
                WorkingDirectory = work,
                ConfigDirectory = cfg,
                TempDirectory = tmp,
                SystemPromptSnapshot = systemPromptSnapshot,
                Model = model,
                Effort = effort,
                Bundle = bundle,
                AccountAuth = auth,
                DisableBackgroundTasks = disableBackgroundTasks,
                DisallowedTools = disallowedTools ?? [],
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class DelegatePermissionCallback(
        Func<ToolPermissionRequest, CancellationToken, ValueTask<ToolPermissionDecision>> handler)
        : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(
            ToolPermissionRequest request,
            CancellationToken ct = default) => handler(request, ct);
    }

    private sealed class TestLineWriter : ILineWriter
    {
        public List<ReadOnlyMemory<byte>> Frames { get; } = [];

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, CancellationToken ct = default)
        {
            Frames.Add(utf8LineWithoutNewline.ToArray());
            return ValueTask.CompletedTask;
        }
    }
}
