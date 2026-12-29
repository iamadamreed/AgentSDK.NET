using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Antigravity;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

[InheritsTests]
public sealed class AntigravityHarnessConformanceTests : HarnessConformanceSuite<AntigravityHarnessDriver>
{
    protected override AgentProviderId ExpectedProviderId => AgentProviderId.Antigravity;

    protected override string RawShellToolName => "run_command";

    protected override AntigravityHarnessDriver CreateDriver(string fakeExecutablePath, TimeProvider timeProvider) =>
        new(fakeExecutablePath, timeProvider);

    protected override void AssertTelemetryOptOut(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        if (!plan.Arguments.Contains("--disable-telemetry", StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Antigravity launch plan must include --disable-telemetry.");
        }
    }

    protected override void AssertIsolation(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        string expectedHome = Path.Combine(spec.ConfigDirectory, "home");
        string expectedMcpPath = Path.Combine(expectedHome, ".gemini", "config", "mcp_config.json");

        if (!string.Equals(plan.Environment.GetValueOrDefault("HOME"), expectedHome, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Antigravity launch plan did not set HOME to isolated home directory.");
        }

        if (!plan.PreLaunchFiles.ContainsKey(expectedMcpPath))
        {
            throw new InvalidOperationException($"Antigravity launch plan missing HOME-relative MCP config at '{expectedMcpPath}'.");
        }
    }

    protected override void AssertModeLaunchPlan(AgentLaunchPlan plan, HarnessStartSpec spec)
    {
        if (!plan.Arguments.Contains("acp", StringComparer.Ordinal)
            || !plan.Arguments.Contains("--stdio", StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Antigravity launch plan must start 'acp --stdio'.");
        }
    }

    protected override async Task<IReadOnlyList<AgentEvent>> CompleteHandshakeAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        Func<ulong> nextLine,
        DateTimeOffset now)
    {
        long initId = ReadJsonRpcId(stdin.Frames[0]);
        string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentInfo":{"name":"Antigravity ACP Server","version":"1.6.3"},"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"resume":{},"fork":{},"close":{} },"promptCapabilities":{"image":true,"audio":true},"mcpCapabilities":{"http":true} } } }""";

        await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(initResponse), now).ConfigureAwait(false);

        long sessionOpenId = ReadJsonRpcId(stdin.Frames[^1]);
        int framesBeforeOpenResponse = stdin.Frames.Count;
        string sessionOpenResponse = $$"""{"jsonrpc":"2.0","id":{{sessionOpenId}},"result":{"sessionId":"agy-vendor-1"} }""";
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
        string chunkFrame = $$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"agy-vendor-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{{deltaText}}"} } } }""";
        collected.AddRange(await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(chunkFrame), now).ConfigureAwait(false));

        string promptResponse = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn","_meta":{"antigravity":{"turnUsage":{"inputTokens":{{inputTokens}},"outputTokens":{{outputTokens}},"cacheReadTokens":{{cacheReadTokens}},"cacheWrite5mTokens":{{cacheWriteTokens}} } } } } }""";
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
        string frame = $$"""{"jsonrpc":"2.0","id":99,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"{{requestId}}","title":"{{rawToolName}}","rawInput":{"command":"ls"} },"options":[{"optionId":"opt-allow","kind":"allow_once"},{"optionId":"opt-deny","kind":"reject_once"}] } }""";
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

        string expected = expectedAllowed ? "opt-allow" : "opt-deny";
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

        string updateFrame = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"agy-vendor-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"tc-1","status":"completed","rawOutput":"__YIELD_WAIT__"}}}""";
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
            throw new InvalidOperationException("Antigravity CancelTurnAsync did not write session/cancel notification.");
        }

        string promptResponse = $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"cancelled"} }""";
        return await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(promptResponse), now).ConfigureAwait(false);
    }

    [Test]
    [Arguments(McpTransportKind.LegacySse, "mcp_sse")]
    [Arguments(McpTransportKind.Stdio, "mcp_stdio")]
    public async Task Rejects_Raw_Unsupported_Mcp_Transports(McpTransportKind transport, string expectedCapability)
    {
        using TempSandbox sandbox = new();
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        McpServerConfig server = transport == McpTransportKind.Stdio
            ? new McpServerConfig { Name = "bad", Transport = transport, Command = "tool" }
            : new McpServerConfig { Name = "bad", Transport = transport, Endpoint = new Uri("https://example.invalid/sse") };

        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New, mcpServers: [server]);

        CapabilityNotSupportedException? planError = await Assert.That(() => driver.PlanLaunch(spec))
            .Throws<CapabilityNotSupportedException>();
        await Assert.That(planError!.Capability).IsEqualTo(expectedCapability);

        CapabilityNotSupportedException? openError = await Assert.That(async () =>
            await driver.OpenConnectionAsync(
                spec,
                new RecordingLineWriter(),
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
                .ConfigureAwait(false))
            .Throws<CapabilityNotSupportedException>();
        await Assert.That(openError!.Capability).IsEqualTo(expectedCapability);
    }

    [Test]
    public async Task SessionNew_Includes_Antigravity_SystemPrompt_Append_Meta()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New, systemPromptSnapshot: "Custom system instruction");

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                spec,
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            long initId = ReadJsonRpcId(stdin.Frames[0]);
            string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":{},"fork":{} } } } }""";
            await connection.OnLineAsync(1, Encoding.UTF8.GetBytes(initResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(ReadJsonRpcMethod(stdin.Frames[^1])).IsEqualTo("session/new");
            using JsonDocument doc = JsonDocument.Parse(stdin.Frames[^1]);
            string? appended = doc.RootElement
                .GetProperty("params")
                .GetProperty("_meta")
                .GetProperty("antigravity")
                .GetProperty("systemPrompt")
                .GetProperty("append")
                .GetString();

            await Assert.That(appended).IsEqualTo("Custom system instruction");
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments(StartMode.Resume, "session/resume")]
    [Arguments(StartMode.Fork, "session/fork")]
    public async Task Handshake_Uses_Expected_SessionOpen_Rpc_Method_For_Resume_And_Fork(StartMode mode, string expectedMethod)
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        HarnessStartSpec spec = sandbox.CreateSpec(
            mode,
            sourceVendorSessionId: mode == StartMode.Fork ? "src-agy-session" : null);

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                spec,
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            long initId = ReadJsonRpcId(stdin.Frames[0]);
            string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":{},"fork":{} } } } }""";
            await connection.OnLineAsync(1, Encoding.UTF8.GetBytes(initResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(ReadJsonRpcMethod(stdin.Frames[^1])).IsEqualTo(expectedMethod);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Handshake_Applies_Model_And_ThoughtLevel_Config_OutOfOrder_Before_Ready_And_PromptFlush()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New, model: "gemini-helium", effort: ReasoningEffort.Low);

        await Assert.That(driver.StaticCapabilities.SupportsReasoningEffort).IsTrue();

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                spec,
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            (IReadOnlyList<AgentEvent> openEvents, int framesBeforeOpen) =
                await AdvanceToConfiguringSessionAsync(connection, stdin, timeProvider).ConfigureAwait(false);

            await Assert.That(openEvents.OfType<AgentProcessEvent>().Count()).IsEqualTo(0);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeOpen + 2);

            (long modelReqId, string? modelVal) = ReadSetConfigOption(stdin.Frames[framesBeforeOpen], "agy-vendor-1", "model");
            (long effortReqId, string? effortVal) = ReadSetConfigOption(stdin.Frames[framesBeforeOpen + 1], "agy-vendor-1", "thought_level");
            await Assert.That(modelVal).IsEqualTo("gemini-helium");
            await Assert.That(effortVal).IsEqualTo("low");

            await connection.SendPromptAsync(PromptInput.FromText("queued"), "q1").ConfigureAwait(false);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeOpen + 2);

            // Respond out of order: thought_level first, then model.
            IReadOnlyList<AgentEvent> midEvents = await connection
                .OnLineAsync(3, Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{effortReqId}},"result":{} }"""), timeProvider.GetUtcNow())
                .ConfigureAwait(false);
            await Assert.That(midEvents.OfType<AgentProcessEvent>().Count()).IsEqualTo(0);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeOpen + 2);

            IReadOnlyList<AgentEvent> readyEvents = await connection
                .OnLineAsync(4, Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{modelReqId}},"result":{} }"""), timeProvider.GetUtcNow())
                .ConfigureAwait(false);
            await Assert.That(readyEvents.OfType<AgentProcessEvent>().Single().Phase).IsEqualTo("ready");
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeOpen + 3);
            await Assert.That(ReadJsonRpcMethod(stdin.Frames[^1])).IsEqualTo("session/prompt");
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Handshake_Fails_With_SessionConfigFailed_When_SetConfigOption_Returns_Error()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New, model: "gemini-helium", effort: ReasoningEffort.Low);

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                spec,
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            (_, int framesBeforeOpen) =
                await AdvanceToConfiguringSessionAsync(connection, stdin, timeProvider).ConfigureAwait(false);

            long effortReqId = ReadJsonRpcId(stdin.Frames[framesBeforeOpen + 1]);
            string errorResp = $$"""{"jsonrpc":"2.0","id":{{effortReqId}},"error":{"code":-32602,"message":"unsupported thought_level"} }""";
            IReadOnlyList<AgentEvent> events = await connection
                .OnLineAsync(3, Encoding.UTF8.GetBytes(errorResp), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            await Assert.That(events.OfType<AgentProcessEvent>().Count()).IsEqualTo(0);
            NoticeEvent notice = events.OfType<NoticeEvent>().Single();
            await Assert.That(notice.Level).IsEqualTo("error");
            await Assert.That(notice.Code).IsEqualTo("acp.session_config_failed");
            await Assert.That(notice.Message).Contains("unsupported thought_level", StringComparison.Ordinal);

            await Assert.That(async () =>
                await connection.SendPromptAsync(PromptInput.FromText("after-fail"), "f1").ConfigureAwait(false))
                .Throws<InvalidOperationException>();
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Usage_TurnId_Does_Not_Drift_After_Cancelled_Or_Exited_Turn()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        IHarnessConnection connection = await driver
            .OpenConnectionAsync(
                sandbox.CreateSpec(StartMode.New),
                stdin,
                new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))
            .ConfigureAwait(false);

        try
        {
            Func<ulong> nextLine = CreateCounter();
            _ = await CompleteHandshakeAsync(connection, stdin, nextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);

            // First turn fails with RPC error (no usage frame emitted).
            await connection.SendPromptAsync(PromptInput.FromText("first"), "turn-alpha").ConfigureAwait(false);
            long firstPromptId = ReadJsonRpcId(stdin.Frames[^1]);
            string firstError = $$"""{"jsonrpc":"2.0","id":{{firstPromptId}},"error":{"code":-32603,"message":"boom"} }""";
            _ = await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(firstError), timeProvider.GetUtcNow()).ConfigureAwait(false);

            // Second turn emits _meta.antigravity.turnUsage without explicit turnId — must match turn-beta, not turn-alpha.
            await connection.SendPromptAsync(PromptInput.FromText("second"), "turn-beta").ConfigureAwait(false);
            long secondPromptId = ReadJsonRpcId(stdin.Frames[^1]);
            string secondNotif = """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","_meta":{"antigravity":{"turnUsage":{"promptTokens":7,"completionTokens":3}}}}}}""";
            IReadOnlyList<AgentEvent> notifEvents = await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(secondNotif), timeProvider.GetUtcNow()).ConfigureAwait(false);
            UsageObservedEvent notifUsage = notifEvents.OfType<UsageObservedEvent>().Single();
            await Assert.That(notifUsage.TurnId).IsEqualTo("turn-beta");
            await Assert.That(notifUsage.InputTokens).IsEqualTo(7UL);
            await Assert.That(notifUsage.OutputTokens).IsEqualTo(3UL);

            string secondDone = $$"""{"jsonrpc":"2.0","id":{{secondPromptId}},"result":{"stopReason":"end_turn"} }""";
            IReadOnlyList<AgentEvent> doneEvents = await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(secondDone), timeProvider.GetUtcNow()).ConfigureAwait(false);
            await Assert.That(doneEvents.OfType<TurnEvent>().Single().TurnId).IsEqualTo("turn-beta");

            // Process exit while a third turn is active clears active turn state cleanly.
            await connection.SendPromptAsync(PromptInput.FromText("third"), "turn-gamma").ConfigureAwait(false);
            IReadOnlyList<AgentEvent> exitEvents = connection.OnProcessExit(new ProcessExitInfo(137, ProcessExitReason.Signaled, string.Empty) { Signal = "SIGKILL" });
            await Assert.That(exitEvents.OfType<TurnEvent>().Single().TurnId).IsEqualTo("turn-gamma");
            await Assert.That(connection.IsQuiet).IsTrue();
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static Func<ulong> CreateCounter()
    {
        ulong current = 0;
        return () => ++current;
    }

    private static async Task<(IReadOnlyList<AgentEvent> OpenEvents, int FramesBeforeOpen)> AdvanceToConfiguringSessionAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        FakeTimeProvider timeProvider)
    {
        long initId = ReadJsonRpcId(stdin.Frames[0]);
        string initResponse = $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":{},"fork":{} } } } }""";
        await connection.OnLineAsync(1, Encoding.UTF8.GetBytes(initResponse), timeProvider.GetUtcNow()).ConfigureAwait(false);

        long openId = ReadJsonRpcId(stdin.Frames[^1]);
        int framesBeforeOpen = stdin.Frames.Count;
        string openResponse = $$"""{"jsonrpc":"2.0","id":{{openId}},"result":{"sessionId":"agy-vendor-1"} }""";
        IReadOnlyList<AgentEvent> openEvents = await connection
            .OnLineAsync(2, Encoding.UTF8.GetBytes(openResponse), timeProvider.GetUtcNow())
            .ConfigureAwait(false);
        return (openEvents, framesBeforeOpen);
    }

    private static (long Id, string? Value) ReadSetConfigOption(
        ReadOnlyMemory<byte> frame,
        string expectedSessionId,
        string expectedConfigId)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        JsonElement root = doc.RootElement;
        if (!string.Equals(root.GetProperty("method").GetString(), "session/set_config_option", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Expected session/set_config_option request.");
        }

        JsonElement parameters = root.GetProperty("params");
        if (!string.Equals(parameters.GetProperty("sessionId").GetString(), expectedSessionId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected sessionId '{expectedSessionId}'.");
        }

        if (!string.Equals(parameters.GetProperty("configId").GetString(), expectedConfigId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected configId '{expectedConfigId}'.");
        }

        return (root.GetProperty("id").GetInt64(), parameters.GetProperty("value").GetString());
    }

    [Test]
    public async Task StaticCapabilities_Reports_Expected_New_Parity_Flags()
    {
        using TempSandbox sandbox = new();
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        await Assert.That(driver.StaticCapabilities.SupportsMcpImageResults).IsTrue();
        await Assert.That(driver.StaticCapabilities.SupportsFallbackModel).IsFalse();
        await Assert.That(driver.StaticCapabilities.SupportsBackgroundTasks).IsFalse();
    }

    [Test]
    public async Task Rejects_NonEmpty_ProviderOptionsJson()
    {
        using TempSandbox sandbox = new();
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));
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
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        RecordingLineWriter stdin = new();
        List<ToolPermissionRequest> observed = [];
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New) with { DisableBuiltInTools = true };
        IHarnessConnection connection = await driver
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
            _ = await CompleteHandshakeAsync(connection, stdin, nextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);

            _ = await DrivePermissionRequestAsync(connection, stdin, "b1", RawShellToolName, nextLine(), timeProvider.GetUtcNow()).ConfigureAwait(false);
            AssertPermissionResponse(stdin.Frames[^1], expectedAllowed: false);
            await Assert.That(observed.Count).IsEqualTo(0);

            _ = await DrivePermissionRequestAsync(connection, stdin, "m1", "mcp__server__tool", nextLine(), timeProvider.GetUtcNow()).ConfigureAwait(false);
            AssertPermissionResponse(stdin.Frames[^1], expectedAllowed: true);
            await Assert.That(observed.Count).IsEqualTo(1);
            await Assert.That(observed[0].CanonicalKind).IsEqualTo(CanonicalToolKind.McpTool);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SessionNew_Emits_EagerMcpServers_Meta_For_AlwaysLoad_Servers()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        AntigravityHarnessDriver driver = CreateDriver(sandbox.FakeExecutablePath, time);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New) with
        {
            McpServers =
            [
                new McpServerConfig { Name = "topics", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("http://127.0.0.1:9001/mcp"), AlwaysLoad = true },
                new McpServerConfig { Name = "lazy", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("http://127.0.0.1:9002/mcp"), AlwaysLoad = false },
                new McpServerConfig { Name = "channel", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("http://127.0.0.1:9003/mcp"), AlwaysLoad = true },
            ],
        };

        RecordingLineWriter stdin = new();
        IHarnessConnection connection = await driver.OpenConnectionAsync(
            spec,
            stdin,
            new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true)))).ConfigureAwait(false);
        ulong line = 0;
        long initId = ReadJsonRpcId(stdin.Frames[0]);
        await connection.OnLineAsync(
            ++line,
            Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"mcpCapabilities":{"http":true} } } }"""),
            time.GetUtcNow()).ConfigureAwait(false);

        using JsonDocument doc = JsonDocument.Parse(stdin.Frames[^1]);
        JsonElement eager = doc.RootElement.GetProperty("params").GetProperty("_meta").GetProperty("antigravity").GetProperty("eagerMcpServers");
        string[] names = [.. eager.EnumerateArray().Select(static e => e.GetString()!)];
        await Assert.That(names).IsEquivalentTo(ExpectedEagerServers);
    }

    private static readonly string[] ExpectedEagerServers = ["channel", "topics"];
}
