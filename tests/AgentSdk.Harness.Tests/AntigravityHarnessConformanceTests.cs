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
        string sessionOpenResponse = $$"""{"jsonrpc":"2.0","id":{{sessionOpenId}},"result":{"sessionId":"agy-vendor-1"} }""";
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
}
