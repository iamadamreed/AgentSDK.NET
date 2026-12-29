using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

public sealed class ClaudePhase2WireContractTests
{
    private static readonly DateTimeOffset s_baseTime = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Driver_Advertises_BackgroundTasks_And_Denies_RemoteTrigger_When_Disabled()
    {
        using TempEnv env = new();
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), new FakeTimeProvider(s_baseTime));

        AgentLaunchPlan disabledPlan = driver.PlanLaunch(env.CreateSpec(StartMode.New, disableBackgroundTasks: true));
        AgentLaunchPlan enabledPlan = driver.PlanLaunch(env.CreateSpec(StartMode.New, disableBackgroundTasks: false));

        await Assert.That(driver.StaticCapabilities.SupportsBackgroundTasks).IsTrue();
        await Assert.That(GetFlagValue(disabledPlan.Arguments, "--disallowedTools"))
            .IsEqualTo("CronCreate,CronDelete,CronList,Monitor,PushNotification,RemoteTrigger,ScheduleWakeup");
        await Assert.That(GetFlagValue(enabledPlan.Arguments, "--disallowedTools")).IsNull();
    }

    [Test]
    public async Task SendPromptAsync_Includes_Uuid_Matching_SendKey()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        TestLineWriter stdin = new();
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), stdin, AllowAll())
            .ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("hello"), "send-key-123").ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(stdin.Frames[^1]);
            await Assert.That(doc.RootElement.GetProperty("type").GetString()).IsEqualTo("user");
            await Assert.That(doc.RootElement.GetProperty("uuid").GetString()).IsEqualTo("send-key-123");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task CommandLifecycle_Emits_Notice_Only_On_Cancelled()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            IReadOnlyList<AgentEvent> queued = await FeedAsync(conn, 1, """{"type":"command_lifecycle","command_uuid":"u-1","state":"queued"}""", time).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> started = await FeedAsync(conn, 2, """{"type":"command_lifecycle","command_uuid":"u-1","state":"started"}""", time).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> completed = await FeedAsync(conn, 3, """{"type":"command_lifecycle","command_uuid":"u-1","state":"completed"}""", time).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> cancelled = await FeedAsync(conn, 4, """{"type":"command_lifecycle","command_uuid":"u-2","state":"cancelled"}""", time).ConfigureAwait(false);

            await Assert.That(queued.Count).IsEqualTo(0);
            await Assert.That(started.Count).IsEqualTo(0);
            await Assert.That(completed.Count).IsEqualTo(0);

            NoticeEvent notice = cancelled.OfType<NoticeEvent>().Single();
            await Assert.That(notice.Code).IsEqualTo("claude.command_cancelled");
            await Assert.That(notice.DataJson).Contains("u-2", StringComparison.Ordinal);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task BackgroundTasks_And_TaskNotices_Update_IsQuiet_And_Emit_Events()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            await Assert.That(conn.IsQuiet).IsTrue();

            const string bgStart = """{"type":"system","subtype":"background_tasks_changed","tasks":[{"task_id":"bg-1","task_type":"local_bash","description":"sleep job","tool_use_id":"toolu_1","start_time":1767225602000}]}""";
            BackgroundTasksChangedEvent changed = (await FeedAsync(conn, 1, bgStart, time).ConfigureAwait(false))
                .OfType<BackgroundTasksChangedEvent>()
                .Single();

            await Assert.That(changed.ActiveTasks.Count).IsEqualTo(1);
            await Assert.That(changed.ActiveTasks[0].TaskId).IsEqualTo("bg-1");
            await Assert.That(changed.ActiveTasks[0].Status).IsEqualTo(BackgroundTaskStatus.Running);
            await Assert.That(changed.ActiveTasks[0].Kind).IsEqualTo("local_bash");
            await Assert.That(changed.ActiveTasks[0].Description).IsEqualTo("sleep job");
            await Assert.That(changed.ActiveTasks[0].ToolUseId).IsEqualTo("toolu_1");
            await Assert.That(changed.ActiveTasks[0].StartedAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1767225602000));
            await Assert.That(conn.IsQuiet).IsFalse();

            NoticeEvent started = (await FeedAsync(conn, 2, """{"type":"system","subtype":"task_started","task_id":"bg-1","is_backgrounded":true}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
            NoticeEvent progress = (await FeedAsync(conn, 3, """{"type":"system","subtype":"task_progress","task_id":"bg-1"}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
            NoticeEvent updated = (await FeedAsync(conn, 4, """{"type":"system","subtype":"task_updated","task_id":"bg-1","patch":{"status":"completed"}}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
            NoticeEvent notif = (await FeedAsync(conn, 5, """{"type":"system","subtype":"task_notification","task_id":"bg-1","status":"completed"}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();

            await Assert.That(started.Code).IsEqualTo("claude.task_started");
            await Assert.That(progress.Code).IsEqualTo("claude.task_progress");
            await Assert.That(updated.Code).IsEqualTo("claude.task_updated");
            await Assert.That(notif.Code).IsEqualTo("claude.task_notification");

            BackgroundTasksChangedEvent cleared = (await FeedAsync(conn, 6, """{"type":"system","subtype":"background_tasks_changed","tasks":[]}""", time).ConfigureAwait(false))
                .OfType<BackgroundTasksChangedEvent>()
                .Single();
            await Assert.That(cleared.ActiveTasks.Count).IsEqualTo(0);
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Subsequent_SystemInit_Refreshes_Metadata_And_Starts_AutonomousTurn_When_Idle_Without_UserUuids()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            IReadOnlyList<AgentEvent> firstInit = await FeedAsync(conn, 1, """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-haiku-4-5","claude_code_version":"2.1.358"}""", time).ConfigureAwait(false);
            await Assert.That(firstInit.OfType<AgentProcessEvent>().Single().Phase).IsEqualTo("ready");

            // Non-empty user_message_uuids must not start an autonomous turn or re-emit ready.
            IReadOnlyList<AgentEvent> userInit = await FeedAsync(conn, 2, """{"type":"system","subtype":"init","session_id":"s-2","model":"claude-sonnet-4","user_message_uuids":["u-1"]}""", time).ConfigureAwait(false);
            await Assert.That(userInit.Count).IsEqualTo(0);
            await Assert.That(conn.VendorSessionId).IsEqualTo("s-2");

            // Absent user_message_uuids with no active prompt starts an autonomous turn.
            IReadOnlyList<AgentEvent> autoInit = await FeedAsync(conn, 3, """{"type":"system","subtype":"init","session_id":"s-3","model":"claude-haiku-4-5"}""", time).ConfigureAwait(false);
            TurnEvent autoStart = autoInit.OfType<TurnEvent>().Single();
            await Assert.That(autoStart.IsCompleted).IsFalse();
            await Assert.That(autoStart.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(autoStart.PromptKey).IsNull();
            await Assert.That(conn.VendorSessionId).IsEqualTo("s-3");
            await Assert.That(conn.IsQuiet).IsFalse();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Lazy_AutonomousTurn_Starts_On_Assistant_Without_Setting_UserInTurn()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            await FeedAsync(conn, 1, """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-haiku-4-5"}""", time).ConfigureAwait(false);
            await FeedAsync(conn, 2, """{"type":"system","subtype":"task_started","task_id":"bg-1","is_backgrounded":true}""", time).ConfigureAwait(false);

            IReadOnlyList<AgentEvent> assistantEvents = await FeedAsync(conn, 3, """{"type":"assistant","message":{"id":"msg-1","content":[{"type":"text","text":"auto reply"}]}}""", time).ConfigureAwait(false);
            TurnEvent autoStart = assistantEvents.OfType<TurnEvent>().Single();
            TranscriptItemEvent item = assistantEvents.OfType<TranscriptItemEvent>().Single();
            await Assert.That(autoStart.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(autoStart.IsCompleted).IsFalse();
            await Assert.That(item.EventId).IsNotEqualTo(autoStart.EventId);
            await Assert.That(conn.IsQuiet).IsFalse();

            IReadOnlyList<AgentEvent> done = await FeedAsync(conn, 4, """{"type":"result","subtype":"success","is_error":false,"duration_ms":20,"model_usage_since_last_result":{}}""", time).ConfigureAwait(false);
            TurnEvent autoEnd = done.OfType<TurnEvent>().Single();
            UsageObservedEvent autoUsage = done.OfType<UsageObservedEvent>().Single();
            await Assert.That(autoEnd.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(autoEnd.TurnId).IsEqualTo(autoStart.TurnId);
            await Assert.That(autoUsage.EstimatedCostUsd).IsEqualTo(0m);
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Lazy_AutonomousTurn_Starts_On_StreamEvent_And_Preserves_Queued_UserTurn()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            await FeedAsync(conn, 1, """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-haiku-4-5"}""", time).ConfigureAwait(false);
            await FeedAsync(conn, 2, """{"type":"system","subtype":"background_tasks_changed","tasks":[{"task_id":"bg-1","task_type":"local_bash"}]}""", time).ConfigureAwait(false);
            await FeedAsync(conn, 3, """{"type":"system","subtype":"background_tasks_changed","tasks":[]}""", time).ConfigureAwait(false);

            IReadOnlyList<AgentEvent> streamEvents = await FeedAsync(conn, 4, """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hi auto"}}}""", time).ConfigureAwait(false);
            TurnEvent lazyStart = streamEvents.OfType<TurnEvent>().Single();
            ContentDeltaEvent delta = streamEvents.OfType<ContentDeltaEvent>().Single();
            await Assert.That(lazyStart.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(lazyStart.IsCompleted).IsFalse();
            await Assert.That(delta.ItemId).IsEqualTo($"{lazyStart.TurnId}:block:0");
            await Assert.That(delta.EventId).IsNotEqualTo(lazyStart.EventId);

            // Simulate a user prompt queued while the autonomous turn is finishing.
            await conn.SendPromptAsync(PromptInput.FromText("next"), "u-queued").ConfigureAwait(false);

            IReadOnlyList<AgentEvent> autoDone = await FeedAsync(conn, 5, """{"type":"result","subtype":"success","is_error":false,"origin":{"kind":"task-notification","producer":"session-task"},"user_message_uuid":null,"duration_ms":100,"model_usage_since_last_result":{"claude-haiku-4-5":{"inputTokens":5,"outputTokens":10,"cacheReadInputTokens":0,"cacheCreationInputTokens":0,"costUSD":0.001,"contextWindow":200000}}}""", time).ConfigureAwait(false);
            TurnEvent autoEnd = autoDone.OfType<TurnEvent>().Single();
            UsageObservedEvent autoUsage = autoDone.OfType<UsageObservedEvent>().Single();
            await Assert.That(autoEnd.Origin).IsEqualTo(TurnOrigin.Autonomous);
            await Assert.That(autoEnd.IsCompleted).IsTrue();
            await Assert.That(autoEnd.TurnId).IsEqualTo(lazyStart.TurnId);
            await Assert.That(autoEnd.PromptKey).IsNull();
            await Assert.That(autoUsage.TurnId).IsEqualTo(lazyStart.TurnId);
            await Assert.That(conn.IsQuiet).IsFalse();

            // Now the queued user turn completes with matching user_message_uuid.
            IReadOnlyList<AgentEvent> userDone = await FeedAsync(conn, 6, """{"type":"result","subtype":"success","is_error":false,"user_message_uuid":"u-queued","duration_ms":50,"model_usage_since_last_result":{"claude-haiku-4-5":{"inputTokens":2,"outputTokens":3,"cacheReadInputTokens":0,"cacheCreationInputTokens":0,"costUSD":0.0005,"contextWindow":200000}}}""", time).ConfigureAwait(false);
            TurnEvent userEnd = userDone.OfType<TurnEvent>().Single();
            await Assert.That(userEnd.Origin).IsEqualTo(TurnOrigin.User);
            await Assert.That(userEnd.PromptKey).IsEqualTo("u-queued");
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task UsageSinceLastResult_Handles_MultiModel_EmptyObject_And_LegacyFallback()
    {
        using JsonDocument emptyDoc = JsonDocument.Parse("""{"total_cost_usd":9.99,"model_usage_since_last_result":{}}""");
        bool emptyOk = ClaudeUsageExtractor.TryExtractUsageSinceLastResult(emptyDoc.RootElement, "claude-haiku-4-5", out var emptyUsage);
        await Assert.That(emptyOk).IsTrue();
        await Assert.That(emptyUsage.Input).IsEqualTo((ulong)0);
        await Assert.That(emptyUsage.Output).IsEqualTo((ulong)0);
        await Assert.That(emptyUsage.CostUsd).IsEqualTo(0m);

        using JsonDocument multiDoc = JsonDocument.Parse("""{"modelUsage":{"claude-haiku-4-5":{"contextWindow":200000}},"model_usage_since_last_result":{"claude-sonnet-4":{"inputTokens":10,"outputTokens":20,"cacheReadInputTokens":30,"cacheCreationInputTokens":15,"costUSD":0.01},"claude-haiku-4-5":{"inputTokens":5,"outputTokens":7,"cacheReadInputTokens":100,"cacheCreationInputTokens":40,"cacheCreationEphemeral5mInputTokens":10,"cacheCreationEphemeral1hInputTokens":30,"costUSD":0.002,"contextWindow":0}}}""");
        bool multiOk = ClaudeUsageExtractor.TryExtractUsageSinceLastResult(multiDoc.RootElement, "claude-haiku-4-5", out var multiUsage);
        await Assert.That(multiOk).IsTrue();
        await Assert.That(multiUsage.Input).IsEqualTo((ulong)15);
        await Assert.That(multiUsage.Output).IsEqualTo((ulong)27);
        await Assert.That(multiUsage.CacheRead).IsEqualTo((ulong)130);
        await Assert.That(multiUsage.CacheWrite5m).IsEqualTo((ulong)25);
        await Assert.That(multiUsage.CacheWrite1h).IsEqualTo((ulong)30);
        await Assert.That(multiUsage.CostUsd).IsEqualTo(0.012m);
        await Assert.That(multiUsage.Model).IsEqualTo("claude-haiku-4-5");
        await Assert.That(multiUsage.ContextWindowTokens).IsEqualTo((ulong)200000);

        using JsonDocument absentDoc = JsonDocument.Parse("""{"usage":{"input_tokens":1,"output_tokens":2},"total_cost_usd":0.05}""");
        bool absentOk = ClaudeUsageExtractor.TryExtractUsageSinceLastResult(absentDoc.RootElement, "claude-haiku-4-5", out _);
        await Assert.That(absentOk).IsFalse();
    }

    [Test]
    public async Task OnProcessExit_Completes_Active_AutonomousTurn_And_Clears_BackgroundTasks()
    {
        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        await FeedAsync(conn, 1, """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-haiku-4-5"}""", time).ConfigureAwait(false);
        await FeedAsync(conn, 2, """{"type":"system","subtype":"background_tasks_changed","tasks":[{"task_id":"bg-1","task_type":"local_bash"}]}""", time).ConfigureAwait(false);
        await FeedAsync(conn, 3, """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-haiku-4-5"}""", time).ConfigureAwait(false);

        IReadOnlyList<AgentEvent> exitEvents = conn.OnProcessExit(new ProcessExitInfo(137, ProcessExitReason.Crash, string.Empty) { Signal = "SIGKILL" });
        TurnEvent autoExit = exitEvents.OfType<TurnEvent>().Single();
        await Assert.That(autoExit.Origin).IsEqualTo(TurnOrigin.Autonomous);
        await Assert.That(autoExit.IsCompleted).IsTrue();
        await Assert.That(autoExit.Outcome).IsEqualTo(TurnOutcome.ProcessExit);
        await Assert.That(conn.IsQuiet).IsTrue();
    }

    [Test]
    public async Task Replay_GoldenFixture_ResumedBudgetAndCostState()
    {
        string raw = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-resumed-budget-and-cost-state.golden.json")).ConfigureAwait(false);
        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        JsonArray processes = doc["processes"]!.AsArray();

        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        JsonObject p2 = processes[1]!.AsObject();

        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.Resume), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            await FeedAsync(conn, 1, p2["initFrame"]!.ToJsonString(), time).ConfigureAwait(false);
            await conn.SendPromptAsync(PromptInput.FromText("first resumed"), "u-turn-2").ConfigureAwait(false);
            IReadOnlyList<AgentEvent> ev1 = await FeedAsync(conn, 2, p2["resultFrames"]![0]!.ToJsonString(), time).ConfigureAwait(false);

            UsageObservedEvent usage1 = ev1.OfType<UsageObservedEvent>().Single();
            TurnEvent turn1 = ev1.OfType<TurnEvent>().Single();
            await Assert.That(usage1.EstimatedCostUsd).IsEqualTo(0.0029852m);
            await Assert.That(turn1.DurationApiMs).IsNull();

            await conn.SendPromptAsync(PromptInput.FromText("over budget"), "u-turn-3").ConfigureAwait(false);
            IReadOnlyList<AgentEvent> ev2 = await FeedAsync(conn, 3, p2["resultFrames"]![1]!.ToJsonString(), time).ConfigureAwait(false);

            UsageObservedEvent usage2 = ev2.OfType<UsageObservedEvent>().Single();
            TurnEvent turn2 = ev2.OfType<TurnEvent>().Single();
            await Assert.That(usage2.EstimatedCostUsd).IsEqualTo(0.0022773m);
            await Assert.That(turn2.Outcome).IsEqualTo(TurnOutcome.BudgetExceeded);
            await Assert.That(turn2.DurationApiMs).IsNull();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Replay_GoldenFixture_BackgroundTasksAndAutonomousTurns()
    {
        string raw = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-background-tasks-and-autonomous-turns.golden.json")).ConfigureAwait(false);
        JsonArray frames = JsonNode.Parse(raw)!["frames"]!.AsArray();

        using TempEnv env = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(env.CreateFakeExe("claude"), time);
        IHarnessConnection conn = await driver
            .OpenConnectionAsync(env.CreateSpec(StartMode.New), new TestLineWriter(), AllowAll())
            .ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("start bg"), "u-bg-1").ConfigureAwait(false);
            List<AgentEvent> all = [];
            ulong line = 1;
            foreach (JsonNode? frame in frames)
            {
                all.AddRange(await FeedAsync(conn, line++, frame!.ToJsonString(), time).ConfigureAwait(false));
            }

            await Assert.That(all.OfType<AgentProcessEvent>().Count(static e => string.Equals(e.Phase, "ready", StringComparison.Ordinal))).IsEqualTo(1);
            await Assert.That(all.OfType<BackgroundTasksChangedEvent>().Count()).IsEqualTo(2);
            await Assert.That(all.OfType<NoticeEvent>().Count(static e => string.Equals(e.Code, "claude.command_cancelled", StringComparison.Ordinal))).IsEqualTo(1);

            TurnEvent userTurnEnd = all.OfType<TurnEvent>().Single(static e => e.IsCompleted && e.Origin == TurnOrigin.User);
            TurnEvent autoTurnStart = all.OfType<TurnEvent>().Single(static e => !e.IsCompleted && e.Origin == TurnOrigin.Autonomous);
            TurnEvent autoTurnEnd = all.OfType<TurnEvent>().Single(static e => e.IsCompleted && e.Origin == TurnOrigin.Autonomous);
            UsageObservedEvent autoUsage = all.OfType<UsageObservedEvent>().Single(u => string.Equals(u.TurnId, autoTurnEnd.TurnId, StringComparison.Ordinal));

            await Assert.That(userTurnEnd.PromptKey).IsEqualTo("u-bg-1");
            await Assert.That(autoTurnEnd.TurnId).IsEqualTo(autoTurnStart.TurnId);
            await Assert.That(autoUsage.EstimatedCostUsd).IsEqualTo(0.0037234m);
            await Assert.That(conn.IsQuiet).IsTrue();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<AgentEvent>> FeedAsync(
        IHarnessConnection conn,
        ulong line,
        string json,
        FakeTimeProvider time) =>
        await conn.OnLineAsync(line, Encoding.UTF8.GetBytes(json), time.GetUtcNow()).ConfigureAwait(false);

    private static DelegatePermissionCallback AllowAll() =>
        new((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true)));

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
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"agentsdk-claude-p2-{Guid.NewGuid():N}");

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

        public HarnessStartSpec CreateSpec(StartMode mode, bool disableBackgroundTasks = true)
        {
            string work = Path.Combine(Root, "work");
            string cfg = Path.Combine(Root, "cfg");
            string tmp = Path.Combine(Root, "tmp");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(cfg);
            Directory.CreateDirectory(tmp);

            return new HarnessStartSpec
            {
                SessionId = new SessionId("claude-p2-session"),
                VendorSessionId = "vendor-p2",
                Mode = mode,
                AgentEpoch = 1,
                WorkingDirectory = work,
                ConfigDirectory = cfg,
                TempDirectory = tmp,
                SystemPromptSnapshot = "system prompt",
                DisableBackgroundTasks = disableBackgroundTasks,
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
