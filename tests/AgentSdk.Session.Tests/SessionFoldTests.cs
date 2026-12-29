using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionFoldTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
    private static readonly SessionId TestSessionId = new("sess-fold-1");

    [Test]
    public async Task Replay_Is_Pure_Deterministic_And_Covers_All_Event_Types()
    {
        SessionSnapshot initial = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
            State = SessionState.AsleepIdle,
            JournalEpoch = "j1",
            UpdatedAtUtc = BaseTime,
        };

        AgentEvent[] events = [.. BuildInitialTurnEvents(), .. BuildFollowUpEvents()];

        SessionSnapshot first = SessionFold.Replay(initial, events);
        SessionSnapshot second = SessionFold.Replay(initial, events);

        await Assert.That(initial.LastSequence).IsEqualTo(0UL);
        await Assert.That(initial.CompletedTurns).IsEqualTo(0);
        await Assert.That(initial.PendingInteractions.Count).IsEqualTo(0);

        await Assert.That(first.LastSequence).IsEqualTo(second.LastSequence);
        await Assert.That(first.TotalInputTokens).IsEqualTo(second.TotalInputTokens);
        await Assert.That(first.TotalSpentUsd).IsEqualTo(second.TotalSpentUsd);
        await Assert.That(first.State).IsEqualTo(second.State);
        await Assert.That(first.LastDetail).IsEqualTo(second.LastDetail);

        await Assert.That(first.LastSequence).IsEqualTo(13UL);
        await Assert.That(first.VendorSessionId).IsEqualTo("vendor-abc");
        await Assert.That(first.AdmittedSendKeys.Contains("key-1")).IsTrue();
        await Assert.That(first.TotalInputTokens).IsEqualTo(300UL);
        await Assert.That(first.TotalOutputTokens).IsEqualTo(150UL);
        await Assert.That(first.TotalCacheReadTokens).IsEqualTo(300UL);
        await Assert.That(first.TotalCacheWriteTokens).IsEqualTo(50UL);
        await Assert.That(first.TotalSpentUsd).IsEqualTo(0.75m);
        await Assert.That(first.LastCacheReadRatio).IsEqualTo(0.0);
        await Assert.That(first.CompletedTurns).IsEqualTo(2);
        await Assert.That(first.PendingInteractions.Count).IsEqualTo(0);
        await Assert.That(first.State).IsEqualTo(SessionState.AsleepIdle);
        await Assert.That(first.SleepReason).IsEqualTo("quota");
        await Assert.That(first.WakeAtUtc).IsEqualTo(BaseTime.AddHours(1));
        await Assert.That(first.LastDetail).IsEqualTo("Process exited (Normal)");
    }

    private static AgentEvent[] BuildInitialTurnEvents() =>
    [
        new SessionStateChangedEvent
        {
            SessionId = TestSessionId, Sequence = 1, JournalEpoch = "j1", EventId = "e1",
            PublishedAtUtc = BaseTime.AddSeconds(1), State = SessionState.Starting, Detail = "boot",
        },
        new AgentProcessEvent
        {
            SessionId = TestSessionId, Sequence = 2, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e2",
            PublishedAtUtc = BaseTime.AddSeconds(2), Phase = "ready", VendorSessionId = "vendor-abc",
        },
        new SendAdmittedEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e3",
            PublishedAtUtc = BaseTime.AddSeconds(3), SendKey = "key-1", Verb = "prompt",
        },
        new TurnEvent
        {
            SessionId = TestSessionId, Sequence = 4, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e4",
            PublishedAtUtc = BaseTime.AddSeconds(4), TurnId = "t-1", IsCompleted = false,
        },
        new ContentDeltaEvent
        {
            SessionId = TestSessionId, Sequence = 0, JournalEpoch = "j1", EventId = "v1",
            ItemId = "i1", ByteOffset = 0, DeltaText = "partial",
        },
        new FlowControlEvent
        {
            SessionId = TestSessionId, Sequence = 0, JournalEpoch = "j1", EventId = "v2", Kind = "pause",
        },
        new UsageObservedEvent
        {
            SessionId = TestSessionId, Sequence = 5, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e5",
            PublishedAtUtc = BaseTime.AddSeconds(5), TurnId = "t-1", Model = "claude-test",
            InputTokens = 100, OutputTokens = 50, CacheReadTokens = 300,
            CacheWrite5mTokens = 40, CacheWrite1hTokens = 10, EstimatedCostUsd = 0.25m, IsTurnTotal = true,
        },
        new UsageObservedEvent
        {
            SessionId = TestSessionId, Sequence = 5, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e5-dup",
            PublishedAtUtc = BaseTime.AddSeconds(6), TurnId = "t-1", Model = "claude-test",
            InputTokens = 9999, EstimatedCostUsd = 99m,
        },
        new TurnEvent
        {
            SessionId = TestSessionId, Sequence = 6, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e6",
            PublishedAtUtc = BaseTime.AddSeconds(6), TurnId = "t-1", IsCompleted = true,
            Outcome = TurnOutcome.Success, StopReason = "end_turn",
        },
    ];

    private static AgentEvent[] BuildFollowUpEvents() =>
    [
        new InteractionRequestedEvent
        {
            SessionId = TestSessionId, Sequence = 7, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e7",
            PublishedAtUtc = BaseTime.AddSeconds(7), InteractionId = "int-1", Kind = "question",
            Title = "Continue?", Options = [new InteractionOption("y", "Yes"), new InteractionOption("n", "No")],
        },
        new TurnEvent
        {
            SessionId = TestSessionId, Sequence = 8, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e8",
            PublishedAtUtc = BaseTime.AddSeconds(8), TurnId = "t-2", IsCompleted = true, Outcome = TurnOutcome.Yielded,
        },
        new InteractionResolvedEvent
        {
            SessionId = TestSessionId, Sequence = 9, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e9",
            PublishedAtUtc = BaseTime.AddSeconds(9), InteractionId = "int-1", Outcome = "answered", OptionId = "y",
        },
        new UsageObservedEvent
        {
            SessionId = TestSessionId, Sequence = 10, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e10",
            PublishedAtUtc = BaseTime.AddSeconds(10), TurnId = "t-3", Model = "claude-test",
            InputTokens = 200, OutputTokens = 100, CacheReadTokens = 0, CacheWrite5mTokens = 0,
            EstimatedCostUsd = 0.50m, IsTurnTotal = true,
        },
        new QuotaObservedEvent
        {
            SessionId = TestSessionId, Sequence = 11, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e11",
            PublishedAtUtc = BaseTime.AddSeconds(11), Provider = AgentProviderId.Claude,
            AccountId = new AccountId("acct-1"), Status = "rejected", LimitingWindow = "5h",
            ResetsAtUtc = BaseTime.AddHours(1),
        },
        new NoticeEvent
        {
            SessionId = TestSessionId, Sequence = 12, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e12",
            PublishedAtUtc = BaseTime.AddSeconds(12), Level = "warning", Code = "cache.miss_on_resume",
            Message = "cache missed",
        },
        new AgentProcessEvent
        {
            SessionId = TestSessionId, Sequence = 13, JournalEpoch = "j1", AgentEpoch = 1, EventId = "e13",
            PublishedAtUtc = BaseTime.AddSeconds(13), Phase = "exited",
            ExitReason = ProcessExitReason.Normal, ExitCode = 0,
        },
    ];

    [Test]
    public async Task Pending_Interaction_Is_Added_Then_Removed_And_CacheReadRatio_Computed()
    {
        SessionSnapshot state = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
        };

        state = SessionFold.Apply(state, new UsageObservedEvent
        {
            SessionId = TestSessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            EventId = "u1",
            TurnId = "t1",
            Model = "m",
            InputTokens = 200,
            CacheReadTokens = 800,
        });
        await Assert.That(state.LastCacheReadRatio).IsEqualTo(0.8);

        state = SessionFold.Apply(state, new InteractionRequestedEvent
        {
            SessionId = TestSessionId,
            Sequence = 2,
            JournalEpoch = "j1",
            EventId = "ir1",
            InteractionId = "int-42",
            Kind = "approval",
            Title = "Approve deploy",
            PayloadJson = "{\"env\":\"prod\"}",
            Options = [new InteractionOption("approve", "Approve")],
        });
        await Assert.That(state.PendingInteractions.ContainsKey("int-42")).IsTrue();
        await Assert.That(state.PendingInteractions["int-42"].Title).IsEqualTo("Approve deploy");

        state = SessionFold.Apply(state, new TurnEvent
        {
            SessionId = TestSessionId,
            Sequence = 3,
            JournalEpoch = "j1",
            EventId = "ty1",
            TurnId = "t1",
            IsCompleted = true,
            Outcome = TurnOutcome.Yielded,
        });
        await Assert.That(state.State).IsEqualTo(SessionState.WaitingExternal);

        state = SessionFold.Apply(state, new InteractionResolvedEvent
        {
            SessionId = TestSessionId,
            Sequence = 4,
            JournalEpoch = "j1",
            EventId = "irs1",
            InteractionId = "int-42",
            Outcome = "approved",
            OptionId = "approve",
        });
        await Assert.That(state.PendingInteractions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Replay_Matches_Apply_With_Bounded_SendKeys_And_Cumulative_Cost()
    {
        SessionSnapshot initial = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
            State = SessionState.AsleepIdle,
            JournalEpoch = "j1",
            UpdatedAtUtc = BaseTime,
            AdmittedSendKeys = new HashSet<string>(["k0"], StringComparer.Ordinal),
        };

        AgentEvent[] events = BuildBoundedSendKeysAndCostEvents();

        SessionSnapshot replayed = SessionFold.Replay(initial, events, treatProcessCostAsCumulative: true, maxAdmittedSendKeys: 2);
        SessionSnapshot folded = initial;
        foreach (AgentEvent evt in events)
        {
            folded = SessionFold.Apply(folded, evt, treatProcessCostAsCumulative: true, maxAdmittedSendKeys: 2);
        }

        await Assert.That(replayed.AdmittedSendKeys.Count).IsEqualTo(2);
        await Assert.That(replayed.AdmittedSendKeys.SetEquals(folded.AdmittedSendKeys)).IsTrue();
        await Assert.That(replayed.AdmittedSendKeys.Contains("k2")).IsTrue();
        await Assert.That(replayed.AdmittedSendKeys.Contains("k3")).IsTrue();
        await Assert.That(replayed.TotalSpentUsd).IsEqualTo(2.50m);
        await Assert.That(replayed.TotalSpentUsd).IsEqualTo(folded.TotalSpentUsd);
        await Assert.That(replayed.LastCumulativeProcessCostUsd).IsEqualTo(folded.LastCumulativeProcessCostUsd);
        await Assert.That(replayed.AgentEpoch).IsEqualTo(2UL);
    }

    private static AgentEvent[] BuildBoundedSendKeysAndCostEvents() =>
    [
        new SendAdmittedEvent
        {
            SessionId = TestSessionId, Sequence = 1, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "s1", SendKey = "k1", Verb = "prompt",
        },
        new SendAdmittedEvent
        {
            SessionId = TestSessionId, Sequence = 2, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "s2", SendKey = "k2", Verb = "prompt",
        },
        new SendAdmittedEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "s3", SendKey = "k3", Verb = "prompt",
        },
        new SendAdmittedEvent
        {
            SessionId = TestSessionId, Sequence = 4, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "s4", SendKey = "k2", Verb = "prompt",
        },
        new UsageObservedEvent
        {
            SessionId = TestSessionId, Sequence = 5, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "u1", TurnId = "t1", Model = "m", InputTokens = 10,
            EstimatedCostUsd = 1.25m, IsTurnTotal = true,
        },
        new UsageObservedEvent
        {
            SessionId = TestSessionId, Sequence = 6, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "u2", TurnId = "t2", Model = "m", InputTokens = 20,
            EstimatedCostUsd = 2.00m, IsTurnTotal = true,
        },
        new UsageObservedEvent
        {
            SessionId = TestSessionId, Sequence = 7, JournalEpoch = "j1", AgentEpoch = 2,
            EventId = "u3", TurnId = "t3", Model = "m", InputTokens = 30,
            EstimatedCostUsd = 0.50m, IsTurnTotal = true,
        },
    ];

    [Test]
    public async Task BackgroundTasks_Replace_And_Clear_On_Terminal_Or_Sleep_Transitions()
    {
        SessionSnapshot initial = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
            State = SessionState.WarmIdle,
            JournalEpoch = "j1",
            UpdatedAtUtc = BaseTime,
        };

        BackgroundTaskInfo taskA = new() { TaskId = "bg-a", Status = BackgroundTaskStatus.Running, Description = "Task A" };
        BackgroundTaskInfo taskB = new() { TaskId = "bg-b", Status = BackgroundTaskStatus.Running, Description = "Task B" };

        AgentEvent[] replaceEvents =
        [
            new BackgroundTasksChangedEvent
            {
                SessionId = TestSessionId, Sequence = 1, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "bg-1", ActiveTasks = [taskA, taskB],
            },
            new BackgroundTasksChangedEvent
            {
                SessionId = TestSessionId, Sequence = 2, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "bg-2", ActiveTasks = [taskB],
            },
        ];

        SessionSnapshot afterReplaceApply = replaceEvents.Aggregate(initial, SessionFold.Apply);
        SessionSnapshot afterReplaceReplay = SessionFold.Replay(initial, replaceEvents);

        await Assert.That(afterReplaceApply.ActiveBackgroundTasks.Count).IsEqualTo(1);
        await Assert.That(afterReplaceApply.ActiveBackgroundTasks.ContainsKey("bg-a")).IsFalse();
        await Assert.That(afterReplaceApply.ActiveBackgroundTasks.ContainsKey("bg-b")).IsTrue();
        await Assert.That(afterReplaceReplay.ActiveBackgroundTasks.Count).IsEqualTo(1);
        await Assert.That(afterReplaceReplay.ActiveBackgroundTasks.ContainsKey("bg-b")).IsTrue();

        AgentEvent[] clearingEvents = BuildClearingEvents();

        foreach (AgentEvent clr in clearingEvents)
        {
            SessionSnapshot byApply = SessionFold.Apply(afterReplaceApply, clr);
            SessionSnapshot byReplay = SessionFold.Replay(afterReplaceApply, [clr]);
            await Assert.That(byApply.ActiveBackgroundTasks.Count).IsEqualTo(0);
            await Assert.That(byReplay.ActiveBackgroundTasks.Count).IsEqualTo(0);
        }
    }

    private static AgentEvent[] BuildClearingEvents() =>
    [
        new SessionStateChangedEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "clr-idle", State = SessionState.AsleepIdle, SleepReason = "idle",
        },
        new SessionStateChangedEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "clr-closed", State = SessionState.Closed,
        },
        new QuotaObservedEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "clr-quota", Provider = AgentProviderId.Claude, AccountId = new AccountId("acct-1"), Status = "rejected",
        },
        new AgentProcessEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "clr-exit", Phase = "exited", ExitReason = ProcessExitReason.Normal, ExitCode = 0,
        },
        new TurnEvent
        {
            SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
            EventId = "clr-turn-quota", TurnId = "t-q", IsCompleted = true, Outcome = TurnOutcome.QuotaLimit,
        },
    ];

    [Test]
    public async Task Autonomous_Turns_Increment_CompletedAutonomousTurns_Only_While_Accumulating_Cost_And_Tokens()
    {
        SessionSnapshot initial = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
            State = SessionState.WarmIdle,
            JournalEpoch = "j1",
            UpdatedAtUtc = BaseTime,
        };

        AgentEvent[] events =
        [
            new TurnEvent
            {
                SessionId = TestSessionId, Sequence = 1, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "u-start", TurnId = "t-user", IsCompleted = false, Origin = TurnOrigin.User,
            },
            new UsageObservedEvent
            {
                SessionId = TestSessionId, Sequence = 2, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "u-usage", TurnId = "t-user", Model = "m", InputTokens = 100, OutputTokens = 20, EstimatedCostUsd = 0.15m,
            },
            new TurnEvent
            {
                SessionId = TestSessionId, Sequence = 3, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "u-end", TurnId = "t-user", IsCompleted = true, Outcome = TurnOutcome.Success, Origin = TurnOrigin.User,
            },
            new TurnEvent
            {
                SessionId = TestSessionId, Sequence = 4, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "a-start", TurnId = "t-auto", IsCompleted = false, Origin = TurnOrigin.Autonomous,
            },
            new UsageObservedEvent
            {
                SessionId = TestSessionId, Sequence = 5, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "a-usage", TurnId = "t-auto", Model = "m", InputTokens = 250, OutputTokens = 50, EstimatedCostUsd = 0.35m,
            },
            new TurnEvent
            {
                SessionId = TestSessionId, Sequence = 6, JournalEpoch = "j1", AgentEpoch = 1,
                EventId = "a-end", TurnId = "t-auto", IsCompleted = true, Outcome = TurnOutcome.Success, Origin = TurnOrigin.Autonomous,
            },
        ];

        SessionSnapshot applied = events.Aggregate(initial, SessionFold.Apply);
        SessionSnapshot replayed = SessionFold.Replay(initial, events);

        foreach (SessionSnapshot snap in new[] { applied, replayed })
        {
            await Assert.That(snap.CompletedTurns).IsEqualTo(1);
            await Assert.That(snap.CompletedAutonomousTurns).IsEqualTo(1);
            await Assert.That(snap.TotalInputTokens).IsEqualTo(350UL);
            await Assert.That(snap.TotalOutputTokens).IsEqualTo(70UL);
            await Assert.That(snap.TotalSpentUsd).IsEqualTo(0.50m);
        }
    }
}
