using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Claude;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

[InheritsTests]
public sealed class ClaudeHarnessConformanceTests : HarnessConformanceSuite<ClaudeHarnessDriver>
{
    protected override AgentProviderId ExpectedProviderId => AgentProviderId.Claude;

    protected override string RawShellToolName => "Bash";

    protected override ClaudeHarnessDriver CreateDriver(string fakeExecutablePath, TimeProvider timeProvider) =>
        new(fakeExecutablePath, timeProvider);

    protected override void AssertTelemetryOptOut(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        if (!string.Equals(plan.Environment.GetValueOrDefault("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"), "1", StringComparison.Ordinal)
            || !string.Equals(plan.Environment.GetValueOrDefault("DISABLE_TELEMETRY"), "1", StringComparison.Ordinal)
            || !string.Equals(plan.Environment.GetValueOrDefault("DISABLE_AUTOUPDATER"), "1", StringComparison.Ordinal)
            || !string.Equals(plan.Environment.GetValueOrDefault("ENABLE_CLAUDEAI_MCP_SERVERS"), "false", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Claude launch plan is missing required telemetry opt-out environment variables.");
        }
    }

    protected override void AssertIsolation(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        string expectedHome = Path.Combine(spec.ConfigDirectory, "home");
        string expectedConfigDir = Path.Combine(spec.ConfigDirectory, "claude");
        if (!string.Equals(plan.Environment.GetValueOrDefault("HOME"), expectedHome, StringComparison.Ordinal)
            || !string.Equals(plan.Environment.GetValueOrDefault("CLAUDE_CONFIG_DIR"), expectedConfigDir, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Claude launch plan did not isolate HOME and CLAUDE_CONFIG_DIR.");
        }
    }

    protected override void AssertModeLaunchPlan(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        bool valid = spec.Mode switch
        {
            StartMode.New => HasFlagPair(plan.Arguments, "--session-id", spec.VendorSessionId),
            StartMode.Resume => HasFlagPair(plan.Arguments, "--resume", spec.VendorSessionId)
                && !plan.Arguments.Contains("--fork-session", StringComparer.Ordinal),
            StartMode.Fork => HasFlagPair(plan.Arguments, "--resume", spec.SourceVendorSessionId!)
                && plan.Arguments.Contains("--fork-session", StringComparer.Ordinal),
            _ => false,
        };

        if (!valid)
        {
            throw new InvalidOperationException($"Claude launch plan arguments did not match mode {spec.Mode}.");
        }
    }

    protected override async Task<IReadOnlyList<AgentEvent>> CompleteHandshakeAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        string initFrame = """{"type":"system","subtype":"init","session_id":"claude-s1","model":"claude-test","claude_code_version":"2.1.356"}""";
        return await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(initFrame), now).ConfigureAwait(false);
    }

    protected override async Task<IReadOnlyList<AgentEvent>> DriveTurnWithUsageAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        PromptInput prompt,
        string sendKey,
        string deltaText,
        ulong inputTokens,
        ulong outputTokens,
        ulong cacheReadTokens,
        ulong cacheWriteTokens,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        await connection.SendPromptAsync(prompt, sendKey).ConfigureAwait(false);

        List<AgentEvent> collected = [];
        string deltaFrame = $$"""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{{deltaText}}"} } }""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(deltaFrame), now).ConfigureAwait(false));

        string resultFrame = $$"""{"type":"result","subtype":"success","duration_ms":100,"stop_reason":"end_turn","is_error":false,"total_cost_usd":0.02,"usage":{"input_tokens":{{inputTokens}},"output_tokens":{{outputTokens}},"cache_read_input_tokens":{{cacheReadTokens}},"cache_creation":{"ephemeral_5m_input_tokens":{{cacheWriteTokens}},"ephemeral_1h_input_tokens":0} },"modelUsage":{"claude-test":{"contextWindow":200000} } }""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(resultFrame), now).ConfigureAwait(false));
        return collected;
    }

    protected override async Task<IReadOnlyList<AgentEvent>> DrivePermissionRequestAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string requestId,
        string rawToolName,
        ulong lineNumber,
        DateTimeOffset now)
    {
        string frame = $$"""{"type":"control_request","request_id":"{{requestId}}","request":{"subtype":"can_use_tool","tool_name":"{{rawToolName}}","input":{"command":"ls"} } }""";
        return await connection.OnLineAsync(lineNumber, Encoding.UTF8.GetBytes(frame), now).ConfigureAwait(false);
    }

    protected override void AssertPermissionResponse(ReadOnlyMemory<byte> frame, bool expectedAllowed)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        string? behavior = doc.RootElement
            .GetProperty("response")
            .GetProperty("response")
            .GetProperty("behavior")
            .GetString();

        string expected = expectedAllowed ? "allow" : "deny";
        if (!string.Equals(behavior, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected permission behavior '{expected}' but got '{behavior}'.");
        }
    }

    protected override async Task<IReadOnlyList<AgentEvent>> DriveYieldTurnAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string sendKey,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        await connection.SendPromptAsync(PromptInput.FromText("wait"), sendKey).ConfigureAwait(false);

        string toolResultFrame = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tc-1","content":"__YIELD_WAIT__"}]}}""";
        List<AgentEvent> collected = [];
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(toolResultFrame), now).ConfigureAwait(false));

        string resultFrame = """{"type":"result","subtype":"success","duration_ms":50,"stop_reason":"end_turn","is_error":false,"usage":{"input_tokens":10,"output_tokens":5}}""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(resultFrame), now).ConfigureAwait(false));
        return collected;
    }

    protected override async Task<IReadOnlyList<AgentEvent>> DriveCancelTurnAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string sendKey,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        await connection.SendPromptAsync(PromptInput.FromText("long task"), sendKey).ConfigureAwait(false);
        int framesBeforeCancel = stdin.Frames.Count;

        await connection.CancelTurnAsync().ConfigureAwait(false);
        if (stdin.Frames.Count != framesBeforeCancel + 1)
        {
            throw new InvalidOperationException("Claude CancelTurnAsync did not write an interrupt control_request.");
        }

        using (JsonDocument doc = JsonDocument.Parse(stdin.Frames[^1]))
        {
            string? subtype = doc.RootElement.GetProperty("request").GetProperty("subtype").GetString();
            if (!string.Equals(subtype, "interrupt", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Expected interrupt subtype but got '{subtype}'.");
            }
        }

        string resultFrame = """{"type":"result","subtype":"error_interrupted","duration_ms":25,"stop_reason":"interrupted","is_error":true,"usage":{"input_tokens":10,"output_tokens":2}}""";
        return await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(resultFrame), now).ConfigureAwait(false);
    }

    [Test]
    public async Task DisableBackgroundTasks_Sets_Env_Var_Only_When_Enabled()
    {
        using TempSandbox sandbox = new();
        ClaudeHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        AgentLaunchPlan disabled = driver.PlanLaunch(sandbox.CreateSpec(StartMode.New, disableBackgroundTasks: true));
        AgentLaunchPlan enabled = driver.PlanLaunch(sandbox.CreateSpec(StartMode.New, disableBackgroundTasks: false));

        await Assert.That(disabled.Environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"]).IsEqualTo("1");
        await Assert.That(enabled.Environment.ContainsKey("CLAUDE_CODE_DISABLE_BACKGROUND_TASKS")).IsFalse();
    }

    [Test]
    public async Task PlanLaunch_Never_Passes_PluginDir_For_Pure_Skills_Bundle()
    {
        using TempSandbox sandbox = new();
        ClaudeHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        MaterializedBundle bundle = new(
            RootDirectory: Path.Combine(sandbox.RootDirectory, "bundle"),
            PluginDirectory: Path.Combine(sandbox.RootDirectory, "bundle", "skills"),
            SkillBinDirectory: Path.Combine(sandbox.RootDirectory, "bundle", "bin"),
            AgentsFilePath: Path.Combine(sandbox.RootDirectory, "bundle", "AGENTS.md"),
            McpConfigPath: null,
            ExtraEnvironment: new Dictionary<string, string>(StringComparer.Ordinal));

        AgentLaunchPlan plan = driver.PlanLaunch(sandbox.CreateSpec(StartMode.New, bundle: bundle));

        await Assert.That(plan.Arguments.Contains("--plugin-dir", StringComparer.Ordinal)).IsFalse();
        await Assert.That(plan.Environment["PATH"]).Contains(bundle.SkillBinDirectory!, StringComparison.Ordinal);
    }

    [Test]
    public async Task PlanLaunch_Writes_SystemPrompt_And_McpConfig_PreLaunchFiles_And_Optional_Flags()
    {
        using TempSandbox sandbox = new();
        ClaudeHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        McpServerConfig[] mcpServers =
        [
            new()
            {
                Name = "http-srv",
                Transport = McpTransportKind.StreamableHttp,
                Endpoint = new Uri("https://example.invalid/mcp"),
            },
            new()
            {
                Name = "stdio-srv",
                Transport = McpTransportKind.Stdio,
                Command = "mcp-tool",
                Args = ["--stdio"],
            },
        ];

        HarnessStartSpec spec = sandbox.CreateSpec(
            StartMode.New,
            mcpServers: mcpServers,
            effort: ReasoningEffort.ExtraHigh,
            model: "claude-test",
            outputJsonSchema: """{"type":"object"}""",
            allowedTools: ["Read", "Grep"],
            disallowedTools: ["Bash"]);

        AgentLaunchPlan plan = driver.PlanLaunch(spec);

        await Assert.That(HasFlagPair(plan.Arguments, "--effort", "xhigh")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--model", "claude-test")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--json-schema", """{"type":"object"}""")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--allowedTools", "Grep,Read")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--disallowedTools", "Bash,CronCreate,CronDelete,CronList,Monitor,PushNotification,RemoteTrigger,ScheduleWakeup")).IsTrue();
        await Assert.That(driver.StaticCapabilities.SupportsBackgroundTasks).IsTrue();

        string claudeConfigDir = Path.Combine(spec.ConfigDirectory, "claude");
        string promptPath = Path.Combine(claudeConfigDir, "system-prompt.txt");
        string mcpPath = Path.Combine(claudeConfigDir, "mcp-config.json");

        await Assert.That(plan.PreLaunchFiles.ContainsKey(promptPath)).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(plan.PreLaunchFiles[promptPath].Span)).IsEqualTo(spec.SystemPromptSnapshot);
        await Assert.That(plan.PreLaunchFiles.ContainsKey(mcpPath)).IsTrue();
    }

    [Test]
    public async Task RateLimit_Rejected_Frame_Produces_QuotaObservedEvent_And_QuotaLimit_Outcome()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        ClaudeHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New),
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            await connection.SendPromptAsync(PromptInput.FromText("hello"), "q-1").ConfigureAwait(false);

            string rateLimitFrame = """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","rateLimitType":"five_hour","utilization":1.0,"resetsAt":1800000000}}""";
            IReadOnlyList<AgentEvent> quotaEvents = await connection
                .OnLineAsync(1, Encoding.UTF8.GetBytes(rateLimitFrame), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            QuotaObservedEvent quota = quotaEvents.OfType<QuotaObservedEvent>().Single();
            await Assert.That(quota.Status).IsEqualTo("rejected");
            await Assert.That(quota.LimitingWindow).IsEqualTo("five_hour");

            string resultFrame = """{"type":"result","subtype":"error_quota","duration_ms":10,"stop_reason":"rate_limit","is_error":true,"usage":{"input_tokens":0,"output_tokens":0}}""";
            IReadOnlyList<AgentEvent> resultEvents = await connection
                .OnLineAsync(2, Encoding.UTF8.GetBytes(resultFrame), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            TurnEvent turn = resultEvents.OfType<TurnEvent>().Single();
            await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.QuotaLimit);
            await Assert.That(turn.QuotaResetAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(1800000000));
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static bool HasFlagPair(IReadOnlyList<string> args, string flag, string value)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal)
                && string.Equals(args[i + 1], value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
