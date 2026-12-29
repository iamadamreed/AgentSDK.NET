using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Grok;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

[InheritsTests]
public sealed class GrokHarnessConformanceTests : HarnessConformanceSuite<GrokHarnessDriver>
{
    protected override AgentProviderId ExpectedProviderId => AgentProviderId.Grok;

    protected override string RawShellToolName => "run_shell";

    protected override GrokHarnessDriver CreateDriver(string fakeExecutablePath, TimeProvider timeProvider) =>
        new(fakeExecutablePath, timeProvider);

    protected override void AssertTelemetryOptOut(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        if (!plan.Arguments.Contains("--no-memory", StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Grok launch plan must include --no-memory.");
        }
    }

    protected override void AssertIsolation(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        string expectedHome = Path.Combine(spec.ConfigDirectory, "home");
        string expectedGrokHome = Path.Combine(spec.ConfigDirectory, "grok-home");

        if (!string.Equals(plan.Environment.GetValueOrDefault("HOME"), expectedHome, StringComparison.Ordinal)
            || !string.Equals(plan.Environment.GetValueOrDefault("GROK_HOME"), expectedGrokHome, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Grok launch plan must isolate both HOME and GROK_HOME.");
        }
    }

    protected override void AssertModeLaunchPlan(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        if (!plan.Arguments.Contains("agent", StringComparer.Ordinal)
            || !plan.Arguments.Contains("stdio", StringComparer.Ordinal)
            || !plan.Arguments.Contains("--no-memory", StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Grok launch plan must start 'agent stdio --no-memory'.");
        }
    }

    protected override async Task<IReadOnlyList<AgentEvent>> CompleteHandshakeAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        long initId = ReadJsonRpcId(stdin.Frames[0]);
        string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"_meta":{"agentVersion":"1.0.116"},"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"close":{},"resume":{} },"promptCapabilities":{"image":true,"audio":false},"mcpCapabilities":{"http":true,"sse":true} } } }""";

        await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(initResponse), now).ConfigureAwait(false);

        long sessionOpenId = ReadJsonRpcId(stdin.Frames[^1]);
        int framesBeforeOpenResponse = stdin.Frames.Count;
        string sessionOpenResponse = $$"""{"jsonrpc":"2.0","id":{{sessionOpenId}},"result":{"sessionId":"grok-vendor-1"} }""";
        IReadOnlyList<AgentEvent> events = await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(sessionOpenResponse), now).ConfigureAwait(false);

        int framesAfterOpenResponse = stdin.Frames.Count;
        for (int i = framesBeforeOpenResponse; i < framesAfterOpenResponse; i++)
        {
            long configId = ReadJsonRpcId(stdin.Frames[i]);
            string configResponse = $$"""{"jsonrpc":"2.0","id":{{configId}},"result":{} }""";
            events = await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(configResponse), now).ConfigureAwait(false);
        }

        return events;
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
        long promptId = ReadJsonRpcId(stdin.Frames[^1]);

        List<AgentEvent> collected = [];
        string chunkFrame = $$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"grok-vendor-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{{deltaText}}"} } } }""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(chunkFrame), now).ConfigureAwait(false));

        string promptResponse = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn","usage":{"inputTokens":{{inputTokens}},"outputTokens":{{outputTokens}},"cacheReadTokens":{{cacheReadTokens}},"cacheWrite5mTokens":{{cacheWriteTokens}} } } }""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(promptResponse), now).ConfigureAwait(false));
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
        string frame = $$"""{"jsonrpc":"2.0","id":99,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"{{requestId}}","title":"{{rawToolName}}","rawInput":{"command":"ls"} },"options":[{"optionId":"grok-allow","kind":"allow_once"},{"optionId":"grok-deny","kind":"reject_once"}] } }""";
        return await connection.OnLineAsync(lineNumber, Encoding.UTF8.GetBytes(frame), now).ConfigureAwait(false);
    }

    protected override void AssertPermissionResponse(ReadOnlyMemory<byte> frame, bool expectedAllowed)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        string? optionId = doc.RootElement
            .GetProperty("result")
            .GetProperty("outcome")
            .GetProperty("optionId")
            .GetString();

        string expected = expectedAllowed ? "grok-allow" : "grok-deny";
        if (!string.Equals(optionId, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected permission optionId '{expected}' but got '{optionId}'.");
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
        long promptId = ReadJsonRpcId(stdin.Frames[^1]);

        string updateFrame = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"grok-vendor-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"tc-1","status":"completed","rawOutput":"__YIELD_WAIT__"}}}""";
        List<AgentEvent> collected = [];
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(updateFrame), now).ConfigureAwait(false));

        string promptResponse = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn"} }""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(promptResponse), now).ConfigureAwait(false));
        return collected;
    }

    protected override async Task<IReadOnlyList<AgentEvent>> DriveCancelTurnAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string sendKey,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        await connection.SendPromptAsync(PromptInput.FromText("long"), sendKey).ConfigureAwait(false);
        long promptId = ReadJsonRpcId(stdin.Frames[^1]);
        int framesBeforeCancel = stdin.Frames.Count;

        await connection.CancelTurnAsync().ConfigureAwait(false);
        if (stdin.Frames.Count != framesBeforeCancel + 1
            || !string.Equals(ReadJsonRpcMethod(stdin.Frames[^1]), "session/cancel", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Grok CancelTurnAsync did not write session/cancel notification.");
        }

        string promptResponse = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"cancelled"} }""";
        return await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(promptResponse), now).ConfigureAwait(false);
    }

    [Test]
    public async Task Supports_Http_Stdio_And_LegacySse_Mcp_And_Optional_Flags()
    {
        using TempSandbox sandbox = new();
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        MaterializedBundle bundle = new(
            RootDirectory: Path.Combine(sandbox.RootDirectory, "bundle"),
            PluginDirectory: Path.Combine(sandbox.RootDirectory, "plugin"),
            SkillBinDirectory: null,
            AgentsFilePath: null,
            McpConfigPath: null,
            ExtraEnvironment: new Dictionary<string, string>(StringComparer.Ordinal));

        McpServerConfig[] servers =
        [
            new() { Name = "http", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("https://example.invalid/mcp") },
            new() { Name = "sse", Transport = McpTransportKind.LegacySse, Endpoint = new Uri("https://example.invalid/sse") },
            new() { Name = "stdio", Transport = McpTransportKind.Stdio, Command = "mcp-cmd" },
        ];

        HarnessStartSpec spec = sandbox.CreateSpec(
            StartMode.New,
            mcpServers: servers,
            bundle: bundle,
            effort: ReasoningEffort.Low,
            model: "grok-4.6",
            disallowedTools: ["WebSearch"]);

        AgentLaunchPlan plan = driver.PlanLaunch(spec);

        List<string> args = [.. plan.Arguments];
        int noMemoryIdx = args.IndexOf("--no-memory");
        int disableWebIdx = args.IndexOf("--disable-web-search");
        int agentIdx = args.IndexOf("agent");
        int noLeaderIdx = args.IndexOf("--no-leader");
        int modelIdx = args.IndexOf("--model");
        int effortIdx = args.IndexOf("--reasoning-effort");
        int pluginDirIdx = args.IndexOf("--plugin-dir");
        int stdioIdx = args.IndexOf("stdio");

        await Assert.That(noMemoryIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(disableWebIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(agentIdx).IsGreaterThan(noMemoryIdx);
        await Assert.That(agentIdx).IsGreaterThan(disableWebIdx);
        await Assert.That(noLeaderIdx).IsGreaterThan(agentIdx);
        await Assert.That(modelIdx).IsGreaterThan(agentIdx);
        await Assert.That(effortIdx).IsGreaterThan(agentIdx);
        await Assert.That(pluginDirIdx).IsGreaterThan(agentIdx);
        await Assert.That(stdioIdx).IsGreaterThan(noLeaderIdx);
        await Assert.That(stdioIdx).IsGreaterThan(modelIdx);
        await Assert.That(stdioIdx).IsGreaterThan(effortIdx);
        await Assert.That(stdioIdx).IsGreaterThan(pluginDirIdx);
        await Assert.That(args[modelIdx + 1]).IsEqualTo("grok-4.6");
        await Assert.That(args[effortIdx + 1]).IsEqualTo("low");
        await Assert.That(args[pluginDirIdx + 1]).IsEqualTo(bundle.PluginDirectory!);
    }

    [Test]
    public async Task Handshake_Uses_Custom_Fork_Method_And_Forces_SupportsFork_And_Effort_Meta()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter newStdin = new();
        HarnessStartSpec newSpec = sandbox.CreateSpec(StartMode.New, effort: ReasoningEffort.ExtraHigh);

        IHarnessConnection newConn = await driver
            .OpenConnectionAsync(
                newSpec,
                newStdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            long initId = ReadJsonRpcId(newStdin.Frames[0]);
            // Intentionally omit sessionCapabilities.fork; Grok driver must still negotiate SupportsFork = true.
            string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"close":{},"resume":{} } } } }""";
            await newConn.OnLineAsync(1, Encoding.UTF8.GetBytes(initResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(newConn.NegotiatedCapabilities.SupportsFork).IsTrue();
            using JsonDocument doc = JsonDocument.Parse(newStdin.Frames[^1]);
            string? effort = doc.RootElement.GetProperty("params").GetProperty("_meta").GetProperty("reasoningEffort").GetString();
            await Assert.That(effort).IsEqualTo("xhigh");
        }
        finally
        {
            await newConn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Fork_Uses_Xai_Method_Source_Fields_And_Extracts_NewSessionId()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter forkStdin = new();
        HarnessStartSpec forkSpec = sandbox.CreateSpec(StartMode.Fork, sourceVendorSessionId: "src-grok-session");
        IHarnessConnection forkConn = await driver
            .OpenConnectionAsync(
                forkSpec,
                forkStdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            long initId = ReadJsonRpcId(forkStdin.Frames[0]);
            string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"close":{},"resume":{} } } } }""";
            await forkConn.OnLineAsync(1, Encoding.UTF8.GetBytes(initResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(ReadJsonRpcMethod(forkStdin.Frames[^1])).IsEqualTo("_x.ai/session/fork");
            using JsonDocument forkReq = JsonDocument.Parse(forkStdin.Frames[^1]);
            JsonElement forkParams = forkReq.RootElement.GetProperty("params");
            await Assert.That(forkParams.GetProperty("sourceSessionId").GetString()).IsEqualTo("src-grok-session");
            await Assert.That(forkParams.GetProperty("sourceCwd").GetString()).IsEqualTo(forkSpec.WorkingDirectory);
            await Assert.That(forkParams.GetProperty("newCwd").GetString()).IsEqualTo(forkSpec.WorkingDirectory);
            await Assert.That(forkParams.TryGetProperty("sessionId", out _)).IsFalse();

            long forkId = ReadJsonRpcId(forkStdin.Frames[^1]);
            string forkResponse = $$"""{"jsonrpc":"2.0","id":{{forkId}},"result":{"newSessionId":"forked-grok-session","parentSessionId":"src-grok-session","chatMessagesCopied":4,"updatesCopied":2,"planStateCopied":false} }""";
            await forkConn.OnLineAsync(2, Encoding.UTF8.GetBytes(forkResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);
            await Assert.That(forkConn.VendorSessionId).IsEqualTo("forked-grok-session");
        }
        finally
        {
            await forkConn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Permission_Requests_And_Usage_Match_Live_Grok_Wire_Schema()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        List<ToolPermissionRequest> captured = [];
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New),
                stdin,
                new DelegatePermissionCallback((req, _) =>
                {
                    captured.Add(req);
                    return ValueTask.FromResult(new ToolPermissionDecision(true));
                }))
            .ConfigureAwait(false);

        try
        {
            _ = await CompleteHandshakeAsync(conn, stdin, CreateCounter(), timeProvider.GetUtcNow()).ConfigureAwait(false);

            string shellPerm = """{"jsonrpc":"2.0","id":10,"method":"session/request_permission","params":{"options":[{"kind":"allow_once","optionId":"allow-once"}],"toolCall":{"toolCallId":"c1","kind":"execute","title":"Execute `vault-check`","_meta":{"x.ai/tool":{"name":"run_terminal_command"}},"rawInput":{"command":"vault-check"} } } }""";
            string mcpPerm = """{"jsonrpc":"2.0","id":11,"method":"session/request_permission","params":{"options":[{"kind":"allow_once","optionId":"allow-once"}],"toolCall":{"toolCallId":"c2","kind":"other","title":"probe_bus__probe_ping","_meta":{"x.ai/tool":{"name":"use_tool"}},"rawInput":{"tool_name":"probe_bus__probe_ping","tool_input":{}} } } }""";
            await conn.OnLineAsync(10, Encoding.UTF8.GetBytes(shellPerm), timeProvider.GetUtcNow()).ConfigureAwait(false);
            await conn.OnLineAsync(11, Encoding.UTF8.GetBytes(mcpPerm), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(captured.Count).IsEqualTo(2);
            await Assert.That(captured[0].RawToolName).IsEqualTo("run_terminal_command");
            await Assert.That(captured[0].CanonicalKind).IsEqualTo(CanonicalToolKind.ShellExec);
            await Assert.That(captured[1].RawToolName).IsEqualTo("probe_bus__probe_ping");
            await Assert.That(captured[1].CanonicalKind).IsEqualTo(CanonicalToolKind.McpTool);

            await conn.SendPromptAsync(PromptInput.FromText("hi"), "u1").ConfigureAwait(false);
            long promptId = ReadJsonRpcId(stdin.Frames[^1]);
            string usageResp = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn","_meta":{"usage":{"inputTokens":120,"outputTokens":15,"cachedReadTokens":40,"cacheCreationTokens":9} } } }""";
            IReadOnlyList<AgentEvent> events = await conn.OnLineAsync(12, Encoding.UTF8.GetBytes(usageResp), timeProvider.GetUtcNow()).ConfigureAwait(false);
            UsageObservedEvent usage = events.OfType<UsageObservedEvent>().Single();
            await Assert.That(usage.InputTokens).IsEqualTo((ulong)120);
            await Assert.That(usage.OutputTokens).IsEqualTo((ulong)15);
            await Assert.That(usage.CacheReadTokens).IsEqualTo((ulong)40);
            await Assert.That(usage.CacheWrite5mTokens).IsEqualTo((ulong)9);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task PlanLaunch_Propagates_AccountAuth_ExtraEnvironment()
    {
        using TempSandbox sandbox = new();
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));
        AccountAuthMaterial auth = new()
        {
            Provider = AgentProviderId.Grok,
            AccountId = new AccountId("grok-test-account"),
            Kind = AccountAuthKind.ApiKey,
            SecretBytes = Encoding.UTF8.GetBytes("xai-test-key"),
            ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["XAI_API_BASE"] = "https://proxy.example.invalid/v1",
                ["GROK_CUSTOM_FLAG"] = "1",
            },
        };

        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New) with { AccountAuth = auth };
        AgentLaunchPlan plan = driver.PlanLaunch(spec);

        await Assert.That(plan.Environment.GetValueOrDefault("XAI_API_BASE")).IsEqualTo("https://proxy.example.invalid/v1");
        await Assert.That(plan.Environment.GetValueOrDefault("GROK_CUSTOM_FLAG")).IsEqualTo("1");
    }

    private static Func<ulong> CreateCounter()
    {
        ulong current = 0;
        return () => ++current;
    }

    [Test]
    public async Task Setup_Notification_Emits_Grok_Setup_NoticeEvent()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New),
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            string setupFrame = """{"jsonrpc":"2.0","method":"_x.ai/session/setup","params":{"step":"mcp_merge","status":"ready"}}""";
            IReadOnlyList<AgentEvent> events = await connection
                .OnLineAsync(1, Encoding.UTF8.GetBytes(setupFrame), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            NoticeEvent notice = events.OfType<NoticeEvent>().Single();
            await Assert.That(notice.Code).IsEqualTo("grok.setup");
            await Assert.That(notice.Message).Contains("mcp_merge", StringComparison.Ordinal);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task StaticCapabilities_Reports_Expected_New_Parity_Flags()
    {
        using TempSandbox sandbox = new();
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        await Assert.That(driver.StaticCapabilities.SupportsMcpImageResults).IsTrue();
        await Assert.That(driver.StaticCapabilities.SupportsFallbackModel).IsFalse();
        await Assert.That(driver.StaticCapabilities.SupportsBackgroundTasks).IsTrue();
    }

    [Test]
    public async Task Rejects_NonEmpty_ProviderOptionsJson()
    {
        using TempSandbox sandbox = new();
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New) with { ProviderOptionsJson = "{}" };

        CapabilityNotSupportedException? planError = await Assert.That(() => driver.PlanLaunch(spec))
            .Throws<CapabilityNotSupportedException>();
        await Assert.That(planError!.Capability).IsEqualTo("provider_options");

        CapabilityNotSupportedException? openError = await Assert.That(async () =>
            await driver.OpenConnectionAsync(
                spec,
                new RecordingLineWriter(),
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
                .ConfigureAwait(false))
            .Throws<CapabilityNotSupportedException>();
        await Assert.That(openError!.Capability).IsEqualTo("provider_options");
    }

    [Test]
    public async Task DisableBuiltInTools_Rejects_BuiltIn_PermissionRequests_FailClosed()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        List<ToolPermissionRequest> observed = [];
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New) with { DisableBuiltInTools = true };
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(
                spec,
                stdin,
                new DelegatePermissionCallback((req, _) =>
                {
                    observed.Add(req);
                    return ValueTask.FromResult(new ToolPermissionDecision(true));
                }))
            .ConfigureAwait(false);

        try
        {
            Func<ulong> nextLine = CreateCounter();
            _ = await CompleteHandshakeAsync(conn, stdin, nextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);

            _ = await DrivePermissionRequestAsync(conn, stdin, "b1", RawShellToolName, nextLine(), timeProvider.GetUtcNow()).ConfigureAwait(false);
            AssertPermissionResponse(stdin.Frames[^1], expectedAllowed: false);
            await Assert.That(observed.Count).IsEqualTo(0);

            string mcpPerm = """{"jsonrpc":"2.0","id":11,"method":"session/request_permission","params":{"options":[{"kind":"allow_once","optionId":"grok-allow"},{"kind":"reject_once","optionId":"grok-deny"}],"toolCall":{"toolCallId":"m1","kind":"other","title":"probe_bus__probe_ping","_meta":{"x.ai/tool":{"name":"use_tool"}},"rawInput":{"tool_name":"probe_bus__probe_ping","tool_input":{}} } } }""";
            await conn.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(mcpPerm), timeProvider.GetUtcNow()).ConfigureAwait(false);
            AssertPermissionResponse(stdin.Frames[^1], expectedAllowed: true);
            await Assert.That(observed.Count).IsEqualTo(1);
            await Assert.That(observed[0].CanonicalKind).IsEqualTo(CanonicalToolKind.McpTool);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments("grok-4.7-beta", true)]
    [Arguments(null, false)]
    [Arguments("   ", false)]
    public async Task InitialSessionConfigOptions_Sets_Model_Only_When_NonWhitespace(string? model, bool expectConfigOption)
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New, model: model),
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            long initId = ReadJsonRpcId(stdin.Frames[0]);
            string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"close":{},"resume":{} } } } }""";
            await conn.OnLineAsync(1, Encoding.UTF8.GetBytes(initResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);

            long openId = ReadJsonRpcId(stdin.Frames[^1]);
            int framesBeforeOpen = stdin.Frames.Count;
            string openResponse = $$"""{"jsonrpc":"2.0","id":{{openId}},"result":{"sessionId":"grok-model-cfg"} }""";
            IReadOnlyList<AgentEvent> openEvents = await conn
                .OnLineAsync(2, Encoding.UTF8.GetBytes(openResponse), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            if (!expectConfigOption)
            {
                await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeOpen);
                await Assert.That(openEvents.OfType<AgentProcessEvent>().Single().Phase).IsEqualTo("ready");
                return;
            }

            await Assert.That(openEvents.OfType<AgentProcessEvent>().Count()).IsEqualTo(0);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeOpen + 1);
            await Assert.That(ReadJsonRpcMethod(stdin.Frames[^1])).IsEqualTo("session/set_config_option");

            using JsonDocument req = JsonDocument.Parse(stdin.Frames[^1]);
            JsonElement parameters = req.RootElement.GetProperty("params");
            await Assert.That(parameters.GetProperty("sessionId").GetString()).IsEqualTo("grok-model-cfg");
            await Assert.That(parameters.GetProperty("configId").GetString()).IsEqualTo("model");
            await Assert.That(parameters.GetProperty("value").GetString()).IsEqualTo(model);

            long configId = req.RootElement.GetProperty("id").GetInt64();
            IReadOnlyList<AgentEvent> readyEvents = await conn
                .OnLineAsync(3, Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{configId}},"result":{} }"""), timeProvider.GetUtcNow())
                .ConfigureAwait(false);
            await Assert.That(readyEvents.OfType<AgentProcessEvent>().Single().Phase).IsEqualTo("ready");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SearchTool_Classifies_As_ToolDiscovery_Via_RawName_And_XaiMeta()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        List<ToolPermissionRequest> captured = [];
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New),
                stdin,
                new DelegatePermissionCallback((req, _) =>
                {
                    captured.Add(req);
                    return ValueTask.FromResult(new ToolPermissionDecision(true));
                }))
            .ConfigureAwait(false);

        try
        {
            _ = await CompleteHandshakeAsync(conn, stdin, CreateCounter(), timeProvider.GetUtcNow()).ConfigureAwait(false);

            string rawNamePerm = """{"jsonrpc":"2.0","id":20,"method":"session/request_permission","params":{"options":[{"kind":"allow_once","optionId":"allow-once"}],"toolCall":{"toolCallId":"s1","title":"search_tool","rawInput":{"query":"foo"} } } }""";
            string metaNamePerm = """{"jsonrpc":"2.0","id":21,"method":"session/request_permission","params":{"options":[{"kind":"allow_once","optionId":"allow-once"}],"toolCall":{"toolCallId":"s2","kind":"other","title":"Discover tool","_meta":{"x.ai/tool":{"name":"search_tool"}},"rawInput":{"query":"bar"} } } }""";
            string metaKindPerm = """{"jsonrpc":"2.0","id":22,"method":"session/request_permission","params":{"options":[{"kind":"allow_once","optionId":"allow-once"}],"toolCall":{"toolCallId":"s3","kind":"other","title":"custom_discovery","_meta":{"x.ai/tool":{"name":"custom_discovery","kind":"search_tool"}},"rawInput":{"query":"baz"} } } }""";

            await conn.OnLineAsync(10, Encoding.UTF8.GetBytes(rawNamePerm), timeProvider.GetUtcNow()).ConfigureAwait(false);
            await conn.OnLineAsync(11, Encoding.UTF8.GetBytes(metaNamePerm), timeProvider.GetUtcNow()).ConfigureAwait(false);
            await conn.OnLineAsync(12, Encoding.UTF8.GetBytes(metaKindPerm), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(captured.Count).IsEqualTo(3);
            await Assert.That(captured[0].CanonicalKind).IsEqualTo(CanonicalToolKind.ToolDiscovery);
            await Assert.That(captured[1].CanonicalKind).IsEqualTo(CanonicalToolKind.ToolDiscovery);
            await Assert.That(captured[2].CanonicalKind).IsEqualTo(CanonicalToolKind.ToolDiscovery);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task MetaUsage_Extracts_NumTurns_And_ApiDurationMs_Onto_TurnEvent()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        GrokHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New),
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            _ = await CompleteHandshakeAsync(conn, stdin, CreateCounter(), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await conn.SendPromptAsync(PromptInput.FromText("hi"), "u-meta").ConfigureAwait(false);
            long promptId = ReadJsonRpcId(stdin.Frames[^1]);
            string usageResp = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn","_meta":{"usage":{"inputTokens":50,"outputTokens":10,"numTurns":3,"apiDurationMs":1420} } } }""";
            IReadOnlyList<AgentEvent> events = await conn.OnLineAsync(10, Encoding.UTF8.GetBytes(usageResp), timeProvider.GetUtcNow()).ConfigureAwait(false);

            TurnEvent turn = events.OfType<TurnEvent>().Single();
            await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Success);
            await Assert.That(turn.NumTurns).IsEqualTo(3);
            await Assert.That(turn.DurationApiMs).IsEqualTo(1420L);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }
}
