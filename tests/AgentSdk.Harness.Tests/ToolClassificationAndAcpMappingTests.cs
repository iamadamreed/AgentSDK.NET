using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class ToolClassificationAndAcpMappingTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Acp_Connection_Maps_Canonical_Tool_Kinds_Emits_Tool_Calls_And_Classifies_Quota_Errors()
    {
        FakeTimeProvider time = new(BaseTime);
        AntigravityHarnessDriver driver = new("/usr/bin/env", time);
        RecordingLineWriter writer = new();
        RecordingPermissionCallback permissions = new();

        HarnessStartSpec spec = CreateSpec(AgentProviderId.Antigravity, "sess-acp-map");
        IHarnessConnection conn = await driver.OpenConnectionAsync(spec, writer, permissions).ConfigureAwait(false);

        await conn.SendPromptAsync(new PromptInput([new TextContentBlock("hello")]), "k1").ConfigureAwait(false);
        await FeedLineAsync(conn, 1, """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"agy","version":"1.0"},"agentCapabilities":{"promptCapabilities":{}}}}""", time).ConfigureAwait(false);
        await FeedLineAsync(conn, 2, """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"vendor-acp-1"}}""", time).ConfigureAwait(false);

        IReadOnlyList<AgentEvent> callEvents = await FeedLineAsync(
            conn,
            3,
            """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"vendor-acp-1","update":{"sessionUpdate":"tool_call","toolCallId":"tc-1","name":"read_file","title":"File probe.txt","rawInput":{"path":"a.txt"}}}}""",
            time).ConfigureAwait(false);
        TranscriptItemEvent? toolCallItem = callEvents.OfType<TranscriptItemEvent>().SingleOrDefault(static e => string.Equals(e.Kind, "tool_call", StringComparison.Ordinal) && string.Equals(e.ToolCallId, "tc-1", StringComparison.Ordinal));
        await Assert.That(toolCallItem).IsNotNull();
        await Assert.That(toolCallItem!.ToolName).IsEqualTo("read_file");

        IReadOnlyList<AgentEvent> updateEvents = await FeedLineAsync(
            conn,
            4,
            """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"vendor-acp-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"tc-1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"__YIELD_WAIT__ waiting"}}]}}}""",
            time).ConfigureAwait(false);
        await Assert.That(updateEvents.OfType<TranscriptItemEvent>().Any(static e => string.Equals(e.Kind, "tool_result", StringComparison.Ordinal) && string.Equals(e.ToolCallId, "tc-1", StringComparison.Ordinal))).IsTrue();

        ulong nextLine = await VerifyAcpPermissionMappingsAsync(conn, permissions, startLine: 5, time).ConfigureAwait(false);

        IReadOnlyList<AgentEvent> errEvents = await FeedLineAsync(
            conn,
            nextLine,
            """{"jsonrpc":"2.0","id":3,"error":{"code":-32000,"message":"RESOURCE_EXHAUSTED: rate limit 429"}}""",
            time).ConfigureAwait(false);
        TurnEvent? turnEnd = errEvents.OfType<TurnEvent>().LastOrDefault(static t => t.IsCompleted);
        await Assert.That(turnEnd?.Outcome).IsEqualTo(TurnOutcome.QuotaLimit);
    }

    [Test]
    public async Task Acp_Completed_TurnEvent_Populates_Model_From_Spec()
    {
        FakeTimeProvider time = new(BaseTime);
        AntigravityHarnessDriver driver = new("/usr/bin/env", time);
        RecordingLineWriter writer = new();
        RecordingPermissionCallback permissions = new();

        HarnessStartSpec spec = CreateSpec(AgentProviderId.Antigravity, "sess-acp-model") with
        {
            Model = "gemini-2.5-pro",
        };
        IHarnessConnection conn = await driver.OpenConnectionAsync(spec, writer, permissions).ConfigureAwait(false);

        await conn.SendPromptAsync(new PromptInput([new TextContentBlock("hello")]), "k1").ConfigureAwait(false);
        await FeedLineAsync(conn, 1, """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"agy","version":"1.0"},"agentCapabilities":{"promptCapabilities":{}}}}""", time).ConfigureAwait(false);
        await FeedLineAsync(conn, 2, """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"vendor-acp-m"}}""", time).ConfigureAwait(false);
        await FeedLineAsync(conn, 3, """{"jsonrpc":"2.0","id":3,"result":{}}""", time).ConfigureAwait(false);
        IReadOnlyList<AgentEvent> events = await FeedLineAsync(conn, 4, """{"jsonrpc":"2.0","id":4,"result":{"stopReason":"end_turn"}}""", time).ConfigureAwait(false);

        TurnEvent turn = events.OfType<TurnEvent>().Single();
        await Assert.That(turn.IsCompleted).IsTrue();
        await Assert.That(turn.Model).IsEqualTo("gemini-2.5-pro");
    }

    [Test]
    public async Task Claude_Connection_Classifies_All_Tools_And_Extracts_Tool_Result_Variants()
    {
        FakeTimeProvider time = new(BaseTime);
        ClaudeHarnessDriver driver = new("/usr/bin/env", time);
        RecordingLineWriter writer = new();
        RecordingPermissionCallback permissions = new();

        HarnessStartSpec spec = CreateSpec(AgentProviderId.Claude, "sess-claude-map");
        IHarnessConnection conn = await driver.OpenConnectionAsync(spec, writer, permissions).ConfigureAwait(false);

        string[] claudeTools = ["Read", "Grep", "Glob", "Edit", "Write", "NotebookEdit", "Bash", "WebFetch", "WebSearch", "mcp__bus__ping", "MysteryTool"];
        ulong lineNo = 1;
        for (int i = 0; i < claudeTools.Length; i++)
        {
            string line = "{\"type\":\"control_request\",\"request_id\":\"req-" + i + "\",\"request\":{\"subtype\":\"can_use_tool\",\"tool_name\":\"" + claudeTools[i] + "\",\"input\":{}}}";
            await FeedLineAsync(conn, lineNo++, line, time).ConfigureAwait(false);
        }

        await Assert.That(permissions.Requests.Select(static r => r.CanonicalKind).ToArray()).IsEquivalentTo(
            new[]
            {
                CanonicalToolKind.FileRead,
                CanonicalToolKind.FileSearch,
                CanonicalToolKind.FileSearch,
                CanonicalToolKind.FileWrite,
                CanonicalToolKind.FileWrite,
                CanonicalToolKind.FileWrite,
                CanonicalToolKind.ShellExec,
                CanonicalToolKind.WebFetch,
                CanonicalToolKind.WebSearch,
                CanonicalToolKind.McpTool,
                CanonicalToolKind.Unknown,
            });

        string toolResultsLine = """{"type":"user","session_id":"v1","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"u1","content":"plain-string"},{"type":"tool_result","tool_use_id":"u2","content":[{"type":"text","text":"line-1"},{"type":"text","text":"line-2"}]},{"type":"tool_result","tool_use_id":"u3","content":{"nested":true}},{"type":"tool_result","tool_use_id":"u4"}]}}""";
        IReadOnlyList<AgentEvent> resultEvents = await FeedLineAsync(conn, lineNo, toolResultsLine, time).ConfigureAwait(false);
        TranscriptItemEvent[] items = resultEvents.OfType<TranscriptItemEvent>().Where(static e => string.Equals(e.Kind, "tool_result", StringComparison.Ordinal)).ToArray();
        await Assert.That(items.Length).IsEqualTo(4);
        await Assert.That(items[0].Text).IsEqualTo("plain-string");
        await Assert.That(items[1].Text).IsEqualTo("line-1\nline-2");
        await Assert.That(items[2].Text).IsEqualTo("""{"nested":true}""");
        await Assert.That(items[3].Text).IsEqualTo(string.Empty);
    }

    private static async Task<ulong> VerifyAcpPermissionMappingsAsync(
        IHarnessConnection conn,
        RecordingPermissionCallback permissions,
        ulong startLine,
        FakeTimeProvider time)
    {
        (string Raw, CanonicalToolKind Expected)[] cases =
        [
            ("read_file", CanonicalToolKind.FileRead),
            ("grep_search", CanonicalToolKind.FileSearch),
            ("edit_file", CanonicalToolKind.FileWrite),
            ("run_command", CanonicalToolKind.ShellExec),
            ("web_fetch", CanonicalToolKind.WebFetch),
            ("web_search", CanonicalToolKind.WebSearch),
            ("call_mcp_tool", CanonicalToolKind.McpTool),
            ("mcp__github__list_issues", CanonicalToolKind.McpTool),
            ("custom_unknown_tool", CanonicalToolKind.Unknown),
        ];

        ulong lineNo = startLine;
        for (int i = 0; i < cases.Length; i++)
        {
            string req = "{\"jsonrpc\":\"2.0\",\"id\":" + (100 + i) + ",\"method\":\"session/request_permission\",\"params\":{\"sessionId\":\"vendor-acp-1\",\"toolCall\":{\"toolCallId\":\"p-" + i + "\",\"title\":\"" + cases[i].Raw + "\",\"rawInput\":{}},\"options\":[{\"optionId\":\"allow\",\"kind\":\"allow_once\",\"name\":\"Allow\"}]}}";
            await FeedLineAsync(conn, lineNo++, req, time).ConfigureAwait(false);
        }

        await Assert.That(permissions.Requests.Count).IsEqualTo(cases.Length);
        for (int i = 0; i < cases.Length; i++)
        {
            await Assert.That(permissions.Requests[i].CanonicalKind).IsEqualTo(cases[i].Expected);
        }

        return lineNo;
    }

    private static ValueTask<IReadOnlyList<AgentEvent>> FeedLineAsync(
        IHarnessConnection conn,
        ulong lineNo,
        string json,
        FakeTimeProvider time)
    {
        return conn.OnLineAsync(lineNo, Encoding.UTF8.GetBytes(json), time.GetUtcNow());
    }

    private static HarnessStartSpec CreateSpec(AgentProviderId provider, string sessionId) => new()
    {
        SessionId = new SessionId(sessionId),
        VendorSessionId = $"vendor-{sessionId}",
        Mode = StartMode.New,
        AgentEpoch = 1,
        WorkingDirectory = "/tmp/work",
        ConfigDirectory = $"/tmp/{provider.Value}-cfg",
        TempDirectory = $"/tmp/{provider.Value}-tmp",
        SystemPromptSnapshot = "test prompt",
    };

    private sealed class RecordingLineWriter : ILineWriter
    {
        public List<string> Lines { get; } = [];

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, CancellationToken ct = default)
        {
            Lines.Add(Encoding.UTF8.GetString(utf8LineWithoutNewline.Span));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPermissionCallback : IRuntimePermissionCallback
    {
        public List<ToolPermissionRequest> Requests { get; } = [];

        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(new ToolPermissionDecision(Allowed: true, Reason: "test"));
        }
    }
}
