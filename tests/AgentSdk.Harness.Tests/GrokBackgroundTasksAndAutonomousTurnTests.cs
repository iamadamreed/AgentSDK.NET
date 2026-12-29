using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Grok;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class GrokBackgroundTasksAndAutonomousTurnTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task StaticCapabilities_Report_BackgroundTasks_Support_Accurately()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver grok = new(sandbox.FakeExecutablePath, time);
        AntigravityHarnessDriver agy = new(sandbox.FakeExecutablePath, time);

        await Assert.That(grok.StaticCapabilities.SupportsBackgroundTasks).IsTrue();
        await Assert.That(agy.StaticCapabilities.SupportsBackgroundTasks).IsFalse();
    }

    [Test]
    public async Task PlanLaunch_Sets_GROK_AUTO_WAKE_When_DisableBackgroundTasks_And_Preserves_Explicit_Value()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);

        HarnessStartSpec disabledSpec = sandbox.CreateSpec("bg-off") with { DisableBackgroundTasks = true };
        AgentLaunchPlan disabledPlan = driver.PlanLaunch(disabledSpec);
        await Assert.That(disabledPlan.Environment.GetValueOrDefault("GROK_AUTO_WAKE")).IsEqualTo("false");

        HarnessStartSpec enabledSpec = sandbox.CreateSpec("bg-on") with { DisableBackgroundTasks = false };
        AgentLaunchPlan enabledPlan = driver.PlanLaunch(enabledSpec);
        await Assert.That(enabledPlan.Environment.ContainsKey("GROK_AUTO_WAKE")).IsFalse();

        HarnessStartSpec overrideSpec = sandbox.CreateSpec("bg-override") with
        {
            DisableBackgroundTasks = true,
            ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GROK_AUTO_WAKE"] = "true",
            },
        };
        AgentLaunchPlan overridePlan = driver.PlanLaunch(overrideSpec);
        await Assert.That(overridePlan.Environment.GetValueOrDefault("GROK_AUTO_WAKE")).IsEqualTo("true");
    }

    private static readonly string[] s_expectedBashOnly = ["bash-1:bash:Running"];
    private static readonly string[] s_expectedBashAndMonitor = ["bash-1:bash", "mon-1:monitor"];
    private static readonly string[] s_expectedSnapTasks = ["bash-2", "sub-1"];
    private static readonly string[] s_expectedSubOnly = ["sub-1"];

    [Test]
    public async Task BackgroundTasks_Snapshot_Replaces_Running_Terminal_Tasks_And_Merges_Subagents()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-snap"), stdin, time, "grok-s1")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            await Assert.That(conn.IsQuiet).IsTrue();

            IReadOnlyList<AgentEvent> bashBg = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/task_backgrounded","params":{"sessionId":"grok-s1","task_snapshot":{"task_id":"bash-1","status":"running","command":"sleep 10"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(bashBg.OfType<BackgroundTasksChangedEvent>().Single().ActiveTasks.Select(static t => $"{t.TaskId}:{t.Kind}:{t.Status}").ToArray())
                .IsEquivalentTo(s_expectedBashOnly);
            await Assert.That(conn.IsQuiet).IsFalse();

            IReadOnlyList<AgentEvent> monBg = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-s1","update":{"sessionUpdate":"task_backgrounded","task_snapshot":{"task_id":"mon-1","status":"running","monitor_description":"watch ci"}}}}""",
                time).ConfigureAwait(false);
            await Assert.That(monBg.OfType<BackgroundTasksChangedEvent>().Single().ActiveTasks.Select(static t => $"{t.TaskId}:{t.Kind}").ToArray())
                .IsEquivalentTo(s_expectedBashAndMonitor);

            await VerifySubagentAndReplaceSnapshotAsync(conn, time, line).ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifySubagentAndReplaceSnapshotAsync(IHarnessConnection conn, FakeTimeProvider time, ulong line)
    {
        IReadOnlyList<AgentEvent> subStart = await SendAsync(
            conn,
            ++line,
            """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-s1","update":{"sessionUpdate":"subagent_spawned","subagent_id":"sub-1","description":"helper"}}}""",
            time).ConfigureAwait(false);
        await Assert.That(subStart.OfType<BackgroundTasksChangedEvent>().Single().ActiveTasks.Count).IsEqualTo(3);

        IReadOnlyList<AgentEvent> subProg = await SendAsync(
            conn,
            ++line,
            """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-s1","update":{"sessionUpdate":"subagent_progress","subagent_id":"sub-1","message":"working"}}}""",
            time).ConfigureAwait(false);
        await Assert.That(subProg.Count).IsEqualTo(0);

        IReadOnlyList<AgentEvent> snap = await SendAsync(
            conn,
            ++line,
            """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-s1","update":{"sessionUpdate":"background_tasks","truncated":true,"tasks":[{"task_id":"bash-2","status":"running","command":"build"},{"task_id":"bash-old","status":"completed"},{"task_id":"bash-err","status":"failed"},{"task_id":"bash-stop","status":"stopped"}]}}}""",
            time).ConfigureAwait(false);
        await Assert.That(snap.OfType<NoticeEvent>().Any(static n => string.Equals(n.Level, "warning", StringComparison.Ordinal))).IsTrue();
        await Assert.That(snap.OfType<BackgroundTasksChangedEvent>().Single().ActiveTasks.Select(static t => t.TaskId).ToArray())
            .IsEquivalentTo(s_expectedSnapTasks);

        IReadOnlyList<AgentEvent> taskDone = await SendAsync(
            conn,
            ++line,
            """{"jsonrpc":"2.0","method":"_x.ai/task_completed","params":{"sessionId":"grok-s1","task_snapshot":{"task_id":"bash-2","status":"completed"}}}""",
            time).ConfigureAwait(false);
        await Assert.That(taskDone.OfType<BackgroundTasksChangedEvent>().Single().ActiveTasks.Select(static t => t.TaskId).ToArray())
            .IsEquivalentTo(s_expectedSubOnly);
        await Assert.That(conn.IsQuiet).IsFalse();

        IReadOnlyList<AgentEvent> subDone = await SendAsync(
            conn,
            ++line,
            """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-s1","update":{"sessionUpdate":"subagent_finished","child_session_id":"sub-1"}}}""",
            time).ConfigureAwait(false);
        await Assert.That(subDone.OfType<BackgroundTasksChangedEvent>().Single().ActiveTasks.Count).IsEqualTo(0);
        await Assert.That(conn.IsQuiet).IsTrue();
    }

    [Test]
    public async Task Synthetic_Fixture_Replays_Without_Duplicate_Completions_Or_Foreign_Leaks()
    {
        string fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "grok-background-autowake.synthetic.golden.json");
        string json = await File.ReadAllTextAsync(fixturePath).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(json);
        string vendorSessionId = doc.RootElement.GetProperty("vendorSessionId").GetString()!;

        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-fixture"), stdin, time, vendorSessionId)
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            List<AgentEvent> all = [];
            foreach (JsonElement frame in doc.RootElement.GetProperty("frames").EnumerateArray())
            {
                all.AddRange(await SendAsync(conn, ++line, frame.GetRawText(), time).ConfigureAwait(false));
            }

            TurnEvent[] turnEvents = [.. all.OfType<TurnEvent>()];
            await Assert.That(turnEvents.Length).IsEqualTo(2);
            await Assert.That(turnEvents[0].TurnId).IsEqualTo("auto-turn-1");
            await Assert.That(turnEvents[0].IsCompleted).IsFalse();
            await Assert.That(turnEvents[0].Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(turnEvents[0].PromptKey).IsNull();

            await Assert.That(turnEvents[1].TurnId).IsEqualTo("auto-turn-1");
            await Assert.That(turnEvents[1].IsCompleted).IsTrue();
            await Assert.That(turnEvents[1].Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(turnEvents[1].Outcome).IsEqualTo(TurnOutcome.Success);
            await Assert.That(turnEvents[1].DurationMs).IsEqualTo(345L);
            await Assert.That(turnEvents[1].NumTurns).IsEqualTo(2);
            await Assert.That(turnEvents[1].DurationApiMs).IsEqualTo(210L);

            await Assert.That(all.OfType<ContentDeltaEvent>().Any(static d => d.DeltaText.Contains("should be ignored", StringComparison.Ordinal))).IsFalse();
            await Assert.That(all.OfType<BackgroundTasksChangedEvent>().SelectMany(static e => e.ActiveTasks).Any(static t => string.Equals(t.TaskId, "foreign-sub", StringComparison.Ordinal))).IsFalse();
            await Assert.That(all.OfType<NoticeEvent>().Any(static n => string.Equals(n.Level, "warning", StringComparison.Ordinal))).IsTrue();
            await Assert.That(all.OfType<UsageObservedEvent>().Single().InputTokens).IsEqualTo(42UL);
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task PromptComplete_Fallback_Completes_Only_Synthetic_Prompts_When_No_User_Turn_Active()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-fallback"), stdin, time, "grok-fb")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            IReadOnlyList<AgentEvent> chunk = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"grok-fb","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"wake"}}}}""",
                time).ConfigureAwait(false);
            await Assert.That(chunk.OfType<TurnEvent>().Single().TurnId).IsEqualTo("auto-turn-1");
            await Assert.That(conn.IsQuiet).IsFalse();

            // Non-synthetic promptId must NOT complete the autonomous turn.
            IReadOnlyList<AgentEvent> ignored = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session/prompt_complete","params":{"sessionId":"grok-fb","promptId":"user-uuid-123","stopReason":"end_turn"}}""",
                time).ConfigureAwait(false);
            await Assert.That(ignored.OfType<TurnEvent>().Count()).IsEqualTo(0);
            await Assert.That(conn.IsQuiet).IsFalse();

            // Synthetic promptId completes via fallback.
            IReadOnlyList<AgentEvent> completed = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session/prompt_complete","params":{"sessionId":"grok-fb","promptId":"subagent-completed-7","stopReason":"end_turn"}}""",
                time).ConfigureAwait(false);
            TurnEvent turnDone = completed.OfType<TurnEvent>().Single();
            await Assert.That(turnDone.IsCompleted).IsTrue();
            await Assert.That(turnDone.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(turnDone.TurnId).IsEqualTo("auto-turn-1");
            await Assert.That(conn.IsQuiet).IsTrue();

            // Replayed same promptId is deduplicated.
            IReadOnlyList<AgentEvent> duplicate = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session/prompt_complete","params":{"sessionId":"grok-fb","promptId":"subagent-completed-7","stopReason":"end_turn"}}""",
                time).ConfigureAwait(false);
            await Assert.That(duplicate.OfType<TurnEvent>().Count()).IsEqualTo(0);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task User_Turn_Ignores_Synthetic_TurnCompleted_And_PromptComplete_Notifications()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-user"), stdin, time, "grok-u1")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            await conn.SendPromptAsync(PromptInput.FromText("hello"), "u-key-1").ConfigureAwait(false);
            long promptId = ReadId(stdin.Frames[^1]);

            IReadOnlyList<AgentEvent> tc = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-u1","update":{"sessionUpdate":"turn_completed","prompt_id":"task-completed-1","stop_reason":"end_turn"}}}""",
                time).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> pc = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session/prompt_complete","params":{"sessionId":"grok-u1","promptId":"task-completed-1","stopReason":"end_turn"}}""",
                time).ConfigureAwait(false);
            await Assert.That(tc.OfType<TurnEvent>().Count()).IsEqualTo(0);
            await Assert.That(pc.OfType<TurnEvent>().Count()).IsEqualTo(0);

            IReadOnlyList<AgentEvent> resp = await SendAsync(
                conn,
                ++line,
                $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn"} }""",
                time).ConfigureAwait(false);
            TurnEvent turn = resp.OfType<TurnEvent>().Single();
            await Assert.That(turn.Origin).IsEqualTo(TurnOrigin.User);
            await Assert.That(turn.PromptKey).IsEqualTo("u-key-1");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task User_Prompt_Queued_During_Autonomous_Turn_Flushes_When_Autonomous_Turn_Completes()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-queue"), stdin, time, "grok-q1")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            _ = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"grok-q1","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"thinking"}}}}""",
                time).ConfigureAwait(false);

            int framesBeforeQueue = stdin.Frames.Count;
            await conn.SendPromptAsync(PromptInput.FromText("next user prompt"), "u-after-auto").ConfigureAwait(false);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeQueue);

            IReadOnlyList<AgentEvent> done = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-q1","update":{"sessionUpdate":"turn_completed","prompt_id":"notifications-9","stop_reason":"end_turn"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(done.OfType<TurnEvent>().Single().Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBeforeQueue + 1);
            await Assert.That(ReadMethod(stdin.Frames[^1])).IsEqualTo("session/prompt");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ProcessExit_Mid_Autonomous_Turn_Emits_Autonomous_ProcessExit_And_Clears_Background_Work()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-exit"), stdin, time, "grok-e1")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            _ = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/task_backgrounded","params":{"sessionId":"grok-e1","task_snapshot":{"task_id":"bash-9","status":"running","command":"sleep 99"}}}""",
                time).ConfigureAwait(false);
            _ = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"grok-e1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"partial"}}}}""",
                time).ConfigureAwait(false);
            await Assert.That(conn.IsQuiet).IsFalse();

            IReadOnlyList<AgentEvent> exitEvents = conn.OnProcessExit(new ProcessExitInfo(1, ProcessExitReason.Crash, "crash"));
            TurnEvent turn = exitEvents.OfType<TurnEvent>().Single();
            await Assert.That(turn.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.ProcessExit);
            await Assert.That(turn.TurnId).IsEqualTo("auto-turn-1");
            await Assert.That(turn.IsCompleted).IsTrue();
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Autonomous_Stop_Outcomes_Map_Error_Quota_Interrupted_And_Yielded()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-outcomes"), stdin, time, "grok-o1")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            IReadOnlyList<AgentEvent> errTurn = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-o1","update":{"sessionUpdate":"turn_completed","prompt_id":"workflow-completed-1","error_message":"boom"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(errTurn.OfType<TurnEvent>().Last().Outcome).IsEqualTo(TurnOutcome.Error);

            IReadOnlyList<AgentEvent> quotaTurn = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-o1","update":{"sessionUpdate":"turn_completed","prompt_id":"scheduler-fired-2","error_kind":"rate_limit_exceeded"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(quotaTurn.OfType<TurnEvent>().Last().Outcome).IsEqualTo(TurnOutcome.QuotaLimit);

            IReadOnlyList<AgentEvent> cancelledTurn = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-o1","update":{"sessionUpdate":"turn_completed","prompt_id":"goal-summary-3","stop_reason":"cancelled"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(cancelledTurn.OfType<TurnEvent>().Last().Outcome).IsEqualTo(TurnOutcome.Interrupted);

            _ = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"grok-o1","update":{"sessionUpdate":"tool_call_update","toolCallId":"y1","status":"completed","rawOutput":"__YIELD_WAIT__"}}}""",
                time).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> yieldedTurn = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-o1","update":{"sessionUpdate":"turn_completed","prompt_id":"plan-resume-4","stop_reason":"end_turn"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(yieldedTurn.OfType<TurnEvent>().Last().Outcome).IsEqualTo(TurnOutcome.Yielded);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Foreign_Session_Notifications_Are_Ignored()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-foreign"), stdin, time, "grok-parent")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            string[] foreignFrames =
            [
                """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"child-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"nope"}}}}""",
                """{"jsonrpc":"2.0","method":"_x.ai/task_backgrounded","params":{"sessionId":"child-1","task_snapshot":{"task_id":"ft-1","status":"running","command":"ls"}}}""",
                """{"jsonrpc":"2.0","method":"_x.ai/task_completed","params":{"sessionId":"child-1","task_snapshot":{"task_id":"ft-1","status":"completed"}}}""",
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"child-1","update":{"sessionUpdate":"subagent_spawned","subagent_id":"fs-1"}}}""",
                """{"jsonrpc":"2.0","method":"_x.ai/session/prompt_complete","params":{"sessionId":"child-1","promptId":"task-completed-9","stopReason":"end_turn"}}""",
            ];

            foreach (string frame in foreignFrames)
            {
                IReadOnlyList<AgentEvent> events = await SendAsync(conn, ++line, frame, time).ConfigureAwait(false);
                await Assert.That(events.Count).IsEqualTo(0);
            }

            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Antigravity_Unsolicited_SessionUpdates_Do_Not_Open_Autonomous_Turns()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        AntigravityHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await driver.OpenConnectionAsync(
            sandbox.CreateSpec("agy-no-auto"),
            stdin,
            new AllowAllPermissions()).ConfigureAwait(false);

        try
        {
            long initId = ReadId(stdin.Frames[0]);
            await SendAsync(conn, 1, $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1} }""", time).ConfigureAwait(false);
            long openId = ReadId(stdin.Frames[^1]);
            await SendAsync(conn, 2, $$"""{"jsonrpc":"2.0","id":{{openId}},"result":{"sessionId":"agy-s1"} }""", time).ConfigureAwait(false);

            IReadOnlyList<AgentEvent> chunk = await SendAsync(
                conn,
                3,
                """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"agy-s1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"hello"}}}}""",
                time).ConfigureAwait(false);
            await Assert.That(chunk.OfType<TurnEvent>().Count()).IsEqualTo(0);
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task CompletedAutonomousPromptIds_Deduplicates_And_Evicts_Fifo_At_64()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(BaseTime);
        GrokHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        RecordingWriter stdin = new();
        IHarnessConnection conn = await OpenAndHandshakeGrokAsync(driver, sandbox.CreateSpec("bg-fifo"), stdin, time, "grok-fifo")
            .ConfigureAwait(false);

        try
        {
            ulong line = 10;
            for (int i = 0; i < 64; i++)
            {
                IReadOnlyList<AgentEvent> done = await SendAsync(
                    conn,
                    ++line,
                    $$"""{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-fifo","update":{"sessionUpdate":"turn_completed","prompt_id":"task-completed-{{i}}","stop_reason":"end_turn"} } }""",
                    time).ConfigureAwait(false);
                await Assert.That(done.OfType<TurnEvent>().Count(static t => t.IsCompleted)).IsEqualTo(1);
            }

            // Still inside 64-entry cap: duplicate is ignored.
            IReadOnlyList<AgentEvent> dup = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session/prompt_complete","params":{"sessionId":"grok-fifo","promptId":"task-completed-0","stopReason":"end_turn"}}""",
                time).ConfigureAwait(false);
            await Assert.That(dup.OfType<TurnEvent>().Count()).IsEqualTo(0);

            // Adding the 65th evicts task-completed-0.
            IReadOnlyList<AgentEvent> next = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-fifo","update":{"sessionUpdate":"turn_completed","prompt_id":"task-completed-64","stop_reason":"end_turn"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(next.OfType<TurnEvent>().Count(static t => t.IsCompleted)).IsEqualTo(1);

            IReadOnlyList<AgentEvent> reaccepted = await SendAsync(
                conn,
                ++line,
                """{"jsonrpc":"2.0","method":"_x.ai/session_notification","params":{"sessionId":"grok-fifo","update":{"sessionUpdate":"turn_completed","prompt_id":"task-completed-0","stop_reason":"end_turn"}}}""",
                time).ConfigureAwait(false);
            await Assert.That(reaccepted.OfType<TurnEvent>().Count(static t => t.IsCompleted)).IsEqualTo(1);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<IHarnessConnection> OpenAndHandshakeGrokAsync(
        GrokHarnessDriver driver,
        HarnessStartSpec spec,
        RecordingWriter stdin,
        FakeTimeProvider time,
        string vendorSessionId)
    {
        IHarnessConnection conn = await driver.OpenConnectionAsync(spec, stdin, new AllowAllPermissions()).ConfigureAwait(false);
        long initId = ReadId(stdin.Frames[0]);
        await SendAsync(conn, 1, $$"""{"jsonrpc":"2.0","id":{{initId}},"result":{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"close":{},"resume":{} } } } }""", time)
            .ConfigureAwait(false);
        long openId = ReadId(stdin.Frames[^1]);
        await SendAsync(conn, 2, $$"""{"jsonrpc":"2.0","id":{{openId}},"result":{"sessionId":"{{vendorSessionId}}"} }""", time)
            .ConfigureAwait(false);
        return conn;
    }

    private static ValueTask<IReadOnlyList<AgentEvent>> SendAsync(
        IHarnessConnection conn,
        ulong lineNumber,
        string json,
        FakeTimeProvider time) =>
        conn.OnLineAsync(lineNumber, Encoding.UTF8.GetBytes(json), time.GetUtcNow());

    private static long ReadId(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private static string? ReadMethod(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.TryGetProperty("method", out JsonElement method) ? method.GetString() : null;
    }

    private sealed class AllowAllPermissions : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default) =>
            ValueTask.FromResult(new ToolPermissionDecision(true));
    }

    private sealed class RecordingWriter : ILineWriter
    {
        public List<ReadOnlyMemory<byte>> Frames { get; } = [];

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
        {
            Frames.Add(line.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestSandbox : IDisposable
    {
        public string RootDirectory { get; } = Path.Combine(Path.GetTempPath(), $"agentsdk-grok-bg-{Guid.NewGuid():N}");
        public string WorkingDirectory { get; }
        public string ConfigDirectory { get; }
        public string TempDirectory { get; }
        public string FakeExecutablePath { get; }

        public TestSandbox()
        {
            WorkingDirectory = Path.Combine(RootDirectory, "work");
            ConfigDirectory = Path.Combine(RootDirectory, "cfg");
            TempDirectory = Path.Combine(RootDirectory, "tmp");
            Directory.CreateDirectory(WorkingDirectory);
            Directory.CreateDirectory(ConfigDirectory);
            Directory.CreateDirectory(TempDirectory);
            FakeExecutablePath = Path.Combine(RootDirectory, OperatingSystem.IsWindows() ? "fake.cmd" : "fake");
            File.WriteAllText(FakeExecutablePath, string.Empty);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    FakeExecutablePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public HarnessStartSpec CreateSpec(string sessionSuffix) => new()
        {
            SessionId = new SessionId(sessionSuffix),
            VendorSessionId = $"vendor-{sessionSuffix}",
            Mode = StartMode.New,
            AgentEpoch = 1,
            WorkingDirectory = WorkingDirectory,
            ConfigDirectory = ConfigDirectory,
            TempDirectory = TempDirectory,
            SystemPromptSnapshot = "system",
        };

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootDirectory))
                {
                    Directory.Delete(RootDirectory, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
