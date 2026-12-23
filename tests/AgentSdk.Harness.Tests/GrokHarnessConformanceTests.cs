using System.Text;
using System.Text.Json;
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
        string sessionOpenResponse = $$"""{"jsonrpc":"2.0","id":{{sessionOpenId}},"result":{"sessionId":"grok-vendor-1"} }""";
        return await connection.OnLineAsync(nextLine(), Encoding.UTF8.GetBytes(sessionOpenResponse), now).ConfigureAwait(false);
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
            model: "grok-4.6",
            disallowedTools: ["WebSearch"]);

        AgentLaunchPlan plan = driver.PlanLaunch(spec);

        await Assert.That(plan.Arguments.Contains("--plugin-dir", StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Arguments.Contains(bundle.PluginDirectory!, StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Arguments.Contains("--disable-web-search", StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Arguments.Contains("grok-4.6", StringComparer.Ordinal)).IsTrue();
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
        }
        finally
        {
            await forkConn.CloseAsync().ConfigureAwait(false);
        }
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
}
