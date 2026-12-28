using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Pricing;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class M10RuntimeAndAccountingTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly SessionId TestSessionId = new("sess-m10-1");

    [Test]
    public async Task SessionFold_Tracks_CacheWriteTiers_And_Normalizes_Cumulative_Costs_Per_Epoch()
    {
        SessionSnapshot initial = CreateBaseSnapshot(TestSessionId, BaseTime);
        AgentEvent[] events = BuildCumulativeCostEvents();

        SessionSnapshot folded = SessionFold.Replay(initial, events, treatProcessCostAsCumulative: true);

        await Assert.That(folded.TotalCacheWrite5mTokens).IsEqualTo(50UL);
        await Assert.That(folded.TotalCacheWrite1hTokens).IsEqualTo(20UL);
        await Assert.That(folded.TotalCacheWriteTokens).IsEqualTo(70UL);
        await Assert.That(folded.TotalSpentUsd).IsEqualTo(0.42m);
        await Assert.That(folded.LastCumulativeProcessCostUsd).IsEqualTo(0.05m);
    }

    private static AgentEvent[] BuildCumulativeCostEvents() =>
    [
        MakeProc(1, 1, "spawned"),
        MakeUsage(2, 1, "t1", 40, 15, 0.10m),
        MakeUsage(3, 1, "t2", 10, 5, 0.25m),
        MakeUsage(4, 1, "t3", 0, 0, 0.25m),
        MakeProc(5, 2, "spawned"),
        MakeUsage(6, 2, "t4", 0, 0, 0.12m),
        MakeUsage(7, 2, "t5", 0, 0, 0.05m),
    ];

    private static AgentProcessEvent MakeProc(ulong seq, ulong epoch, string phase) => new()
    {
        SessionId = TestSessionId,
        Sequence = seq,
        JournalEpoch = "j1",
        AgentEpoch = epoch,
        EventId = $"p{seq}",
        PublishedAtUtc = BaseTime.AddSeconds(seq),
        Phase = phase,
    };

    private static UsageObservedEvent MakeUsage(ulong seq, ulong epoch, string turnId, ulong cw5m, ulong cw1h, decimal cost) => new()
    {
        SessionId = TestSessionId,
        Sequence = seq,
        JournalEpoch = "j1",
        AgentEpoch = epoch,
        EventId = $"u{seq}",
        PublishedAtUtc = BaseTime.AddSeconds(seq),
        TurnId = turnId,
        Model = "custom-model",
        CacheWrite5mTokens = cw5m,
        CacheWrite1hTokens = cw1h,
        EstimatedCostUsd = cost,
        IsTurnTotal = true,
    };

    private static SessionSnapshot CreateBaseSnapshot(SessionId sessionId, DateTimeOffset updatedAt) => new()
    {
        SessionId = sessionId,
        Provider = AgentProviderId.Claude,
        JournalEpoch = "j1",
        UpdatedAtUtc = updatedAt,
    };

    [Test]
    public async Task SessionFold_Handles_UnknownAgentEvent_And_Bounds_AdmittedSendKeys()
    {
        SessionSnapshot state = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
            JournalEpoch = "j1",
            UpdatedAtUtc = BaseTime,
        };

        state = SessionFold.Apply(state, new UnknownAgentEvent
        {
            SessionId = TestSessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            EventId = "unk-1",
            RawDiscriminator = "future_event_v2",
            RawPayloadJson = "{\"extra\":true}",
        });
        state = SessionFold.Apply(state, new UnknownAgentEvent
        {
            SessionId = TestSessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            EventId = "unk-dup",
            RawDiscriminator = "future_event_v2",
        });

        await Assert.That(state.UnknownEventCount).IsEqualTo(1);
        await Assert.That(state.LastSequence).IsEqualTo(1UL);

        for (ulong i = 1; i <= 5; i++)
        {
            state = SessionFold.Apply(
                state,
                new SendAdmittedEvent
                {
                    SessionId = TestSessionId,
                    Sequence = i + 1,
                    JournalEpoch = "j1",
                    EventId = $"sa-{i}",
                    SendKey = $"key-{i}",
                    Verb = "prompt",
                },
                treatProcessCostAsCumulative: false,
                maxAdmittedSendKeys: 3);
        }

        int defaultMax = SessionFold.DefaultMaxAdmittedSendKeys;
        await Assert.That(defaultMax).IsEqualTo(1024);
        await Assert.That(state.AdmittedSendKeys.Count).IsEqualTo(3);
        await Assert.That(state.AdmittedSendKeys.Contains("key-1")).IsFalse();
        await Assert.That(state.AdmittedSendKeys.Contains("key-2")).IsFalse();
        await Assert.That(state.AdmittedSendKeys.Contains("key-3")).IsTrue();
        await Assert.That(state.AdmittedSendKeys.Contains("key-4")).IsTrue();
        await Assert.That(state.AdmittedSendKeys.Contains("key-5")).IsTrue();
    }

    [Test]
    public async Task SessionRuntime_Uses_TokenFirst_Pricing_And_Cumulative_Fallback()
    {
        string tempRoot = CreateTempDirectory("pricing");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            InMemoryHarnessDriver driver = CreatePricingTestDriver(new SessionId("sess-price"));
            DefaultModelPricingCatalog catalog = new(
                [new ModelPriceEntry("custom-known", new DateOnly(2026, 1, 1), 2.00m, 4.00m, 0.20m, 2.00m, 2.00m)]);

            SessionRuntime runtime = CreateRuntime(
                tempRoot, "sess-price", driver, CreateEchoHost(time), store, time,
                configure: o => o with { PricingCatalog = catalog, TreatProcessCostAsCumulative = true, WorkerEpoch = 7 });
            try
            {
                _ = await runtime.SendAsync("Turn 1").ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.TotalSpentUsd).IsEqualTo(4.00m);

                _ = await runtime.SendAsync("Turn 2").ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.TotalSpentUsd).IsEqualTo(5.10m);

                _ = await runtime.SendAsync("Turn 3").ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.TotalSpentUsd).IsEqualTo(5.35m);

                await Assert.That(runtime.CurrentSnapshot.JournalEpoch).IsEqualTo("j1");
                await Assert.That(runtime.CurrentSnapshot.WorkerEpoch).IsEqualTo(7UL);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static InMemoryHarnessDriver CreatePricingTestDriver(SessionId sessionId)
    {
        int turnIdx = 0;
        return CreateScriptedDriver((lineNo, _, ts) =>
        {
            int current = Interlocked.Increment(ref turnIdx);
            UsageObservedEvent usage = current == 1
                ? new UsageObservedEvent
                {
                    SessionId = sessionId,
                    JournalEpoch = "a1",
                    EventId = $"u-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = "t1",
                    Model = "custom-known",
                    InputTokens = 1_000_000,
                    OutputTokens = 500_000,
                    EstimatedCostUsd = 999m,
                    IsTurnTotal = true,
                }
                : new UsageObservedEvent
                {
                    SessionId = sessionId,
                    JournalEpoch = "a1",
                    EventId = $"u-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t{current}",
                    Model = "unlisted-model",
                    InputTokens = 100,
                    EstimatedCostUsd = current == 2 ? 1000.10m : 1000.35m,
                    IsTurnTotal = true,
                };
            return
            [
                usage,
                MakeCompletedTurn(sessionId, lineNo, $"t{current}", TurnOutcome.Success, ts),
            ];
        });
    }

    private static TurnEvent MakeCompletedTurn(SessionId sessionId, ulong lineNo, string turnId, TurnOutcome outcome, DateTimeOffset ts) => new()
    {
        SessionId = sessionId,
        JournalEpoch = "a1",
        EventId = $"te-{lineNo}",
        SourceTimestampUtc = ts,
        PublishedAtUtc = ts,
        TurnId = turnId,
        IsCompleted = true,
        Outcome = outcome,
    };

    [Test]
    public async Task SessionRuntime_Exempts_WaitingExternal_From_Watchdogs_And_Preserves_State()
    {
        string tempRoot = CreateTempDirectory("wait-exempt");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sessionId = new("sess-wait-1");
            List<FlowControlEvent> flowEvents = [];
            using CancellationTokenSource watchCts = new();
            Task watchTask = CollectFlowEventsAsync(store, sessionId, flowEvents, watchCts.Token);
            InMemoryHarnessDriver driver = CreateScriptedDriver((lineNo, _, ts) =>
                [MakeCompletedTurn(sessionId, lineNo, "t-wait", TurnOutcome.Success, ts)]);
            SessionRuntime runtime = CreateRuntime(
                tempRoot, sessionId.Value, driver, CreateEchoHost(time), store, time,
                configure: o => o with
                {
                    MaxSessionLifetime = TimeSpan.FromMinutes(10),
                    TurnStallTimeout = TimeSpan.FromMinutes(1),
                    DefaultTurnTimeout = TimeSpan.FromMinutes(5),
                    PermissionEvaluationTimeout = TimeSpan.FromMinutes(2),
                    IdleSleepTimeout = TimeSpan.FromMinutes(1),
                });
            try
            {
                await AssertWaitingExternalSurvivesWatchdogsAsync(runtime, time, flowEvents).ConfigureAwait(false);
            }
            finally
            {
                await watchCts.CancelAsync().ConfigureAwait(false);
                await AwaitCanceledAsync(watchTask).ConfigureAwait(false);
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task AssertWaitingExternalSurvivesWatchdogsAsync(
        SessionRuntime runtime,
        FakeTimeProvider time,
        List<FlowControlEvent> flowEvents)
    {
        string interactionId = await runtime.RegisterYieldInteractionAsync("question", "Deploy to prod?")
            .ConfigureAwait(false);
        await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WaitingExternal);
        await Assert.That(runtime.CurrentSnapshot.PendingInteractions.ContainsKey(interactionId)).IsTrue();

        time.Advance(TimeSpan.FromHours(6));
        await Task.Delay(50).ConfigureAwait(false);
        await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WaitingExternal);

        TurnResult result = await runtime.SendAsync("Status ping").ConfigureAwait(false);
        await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
        await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WaitingExternal);

        time.Advance(TimeSpan.FromHours(6));
        await WaitUntilAsync(() => HasFlowKind(flowEvents, "heartbeat"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    [Test]
    public async Task SessionRuntime_Decouples_Permission_Evaluation_Off_Actor_And_Survives_Cancel()
    {
        string tempRoot = CreateTempDirectory("off-actor");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sessionId = new("sess-perm-off");
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ToolPermissionDecision?[] captured = [null];
            InMemoryHarnessDriver driver = CreatePermissionDriver(sessionId, captured, completed);

            SessionRuntime runtime = CreateRuntime(
                tempRoot, sessionId.Value, driver, CreateEchoHost(time), store, time,
                permissionPolicy: new BlockingPermissionPolicy(entered));
            try
            {
                Task<TurnResult> turnTask = runtime.SendAsync("Run guarded command");
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await runtime.InterruptAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await Assert.That(captured[0]).IsNotNull();
                await Assert.That(captured[0]!.Value.Allowed).IsFalse();
                TurnResult turn = await turnTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Interrupted);

                await runtime.SleepAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static InMemoryHarnessDriver CreatePermissionDriver(
        SessionId sessionId,
        ToolPermissionDecision?[] captured,
        TaskCompletionSource completed) => new(AgentProviderId.Claude)
        {
            ConnectionOpened = (conn, stdin, permCallback) =>
            {
                conn.SendPromptHandler = async (_, sendKey, ct) =>
                    await stdin.WriteLineAsync(Encoding.UTF8.GetBytes($"perm:{sendKey}"), ct).ConfigureAwait(false);
                conn.LineHandler = async (lineNo, line, ts, ct) =>
                {
                    string text = Encoding.UTF8.GetString(line.Span);
                    if (text.StartsWith("perm:", StringComparison.Ordinal))
                    {
                        captured[0] = await permCallback
                            .EvaluateAsync(new ToolPermissionRequest("r1", "Bash", CanonicalToolKind.ShellExec, "{}"), ct)
                            .ConfigureAwait(false);
                        completed.TrySetResult();
                    }

                    return [MakeCompletedTurn(sessionId, lineNo, "t1", TurnOutcome.Interrupted, ts)];
                };
            },
        };

    [Test]
    public async Task SessionRuntime_ResolveInteraction_Is_Idempotent_Rejects_Unknown_And_Expired()
    {
        string tempRoot = CreateTempDirectory("resolve-idem");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sessionId = new("sess-resolve");
            int promptCount = 0;
            InMemoryHarnessDriver driver = CreateScriptedDriver((lineNo, _, ts) =>
                [MakeCompletedTurn(sessionId, lineNo, $"t-{Interlocked.Increment(ref promptCount)}", TurnOutcome.Success, ts)]);
            SessionRuntime runtime = CreateRuntime(
                tempRoot, sessionId.Value, driver, CreateEchoHost(time), store, time,
                configure: o => o with { InteractionAnswerTtl = TimeSpan.FromMinutes(30) });
            try
            {
                await AssertResolveInteractionRulesAsync(runtime, time, () => Volatile.Read(ref promptCount))
                    .ConfigureAwait(false);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task AssertResolveInteractionRulesAsync(
        SessionRuntime runtime,
        FakeTimeProvider time,
        Func<int> getPromptCount)
    {
        await Assert.That(() => runtime.ResolveInteractionAsync(new InteractionResolution
        {
            InteractionId = "does-not-exist",
            Outcome = "answered",
        })).Throws<KeyNotFoundException>();

        string expiredId = await runtime.RegisterYieldInteractionAsync("approval", "Ship v1?").ConfigureAwait(false);
        time.Advance(TimeSpan.FromMinutes(31));
        await Assert.That(() => runtime.ResolveInteractionAsync(new InteractionResolution
        {
            InteractionId = expiredId,
            Outcome = "approved",
        })).Throws<TimeoutException>();

        string liveId = await runtime.RegisterYieldInteractionAsync("approval", "Ship v2?").ConfigureAwait(false);
        InteractionResolution resolution = new() { InteractionId = liveId, Outcome = "approved", ResolvedBy = "operator" };
        await runtime.ResolveInteractionAsync(resolution).ConfigureAwait(false);
        await WaitUntilAsync(() => getPromptCount() == 1, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        await runtime.ResolveInteractionAsync(resolution).ConfigureAwait(false);
        await Assert.That(getPromptCount()).IsEqualTo(1);
    }

    [Test]
    public async Task SessionRuntime_Emits_Evicted_FlowControlEvent_When_SendKeys_Exceed_Bound()
    {
        string tempRoot = CreateTempDirectory("evict-fc");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sessionId = new("sess-evict");
            List<FlowControlEvent> flowEvents = [];
            using CancellationTokenSource watchCts = new();
            Task watchTask = CollectFlowEventsAsync(store, sessionId, flowEvents, watchCts.Token);
            InMemoryHarnessDriver driver = CreateScriptedDriver((lineNo, _, ts) =>
                [MakeCompletedTurn(sessionId, lineNo, $"t-{lineNo}", TurnOutcome.Success, ts)]);
            SessionRuntime runtime = CreateRuntime(
                tempRoot, sessionId.Value, driver, CreateEchoHost(time), store, time,
                configure: o => o with { MaxAdmittedSendKeys = 2 });
            try
            {
                _ = await runtime.SendAsync("1", new SendOptions { IdempotencyKey = "k1" }).ConfigureAwait(false);
                _ = await runtime.SendAsync("2", new SendOptions { IdempotencyKey = "k2" }).ConfigureAwait(false);
                _ = await runtime.SendAsync("3", new SendOptions { IdempotencyKey = "k3" }).ConfigureAwait(false);

                await Assert.That(runtime.CurrentSnapshot.AdmittedSendKeys.Count).IsEqualTo(2);
                await Assert.That(runtime.CurrentSnapshot.AdmittedSendKeys.Contains("k1")).IsFalse();
                await Assert.That(runtime.CurrentSnapshot.AdmittedSendKeys.Contains("k3")).IsTrue();
                await WaitUntilAsync(() => HasFlowKind(flowEvents, "evicted"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            finally
            {
                await watchCts.CancelAsync().ConfigureAwait(false);
                await AwaitCanceledAsync(watchTask).ConfigureAwait(false);
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private sealed class BlockingPermissionPolicy(TaskCompletionSource entered) : IPermissionPolicy
    {
        public async ValueTask<ToolPermissionDecision> EvaluateAsync(
            ToolPermissionRequest request,
            CancellationToken ct = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new ToolPermissionDecision(Allowed: true);
        }
    }

    private static InMemoryHarnessDriver CreateScriptedDriver(
        Func<ulong, ReadOnlyMemory<byte>, DateTimeOffset, IReadOnlyList<AgentEvent>> onLine) => new(AgentProviderId.Claude)
        {
            ConnectionOpened = (conn, stdin, _) =>
            {
                conn.SendPromptHandler = async (_, sendKey, ct) =>
                    await stdin.WriteLineAsync(Encoding.UTF8.GetBytes(sendKey), ct).ConfigureAwait(false);
                conn.LineHandler = (lineNo, line, ts, _) => ValueTask.FromResult(onLine(lineNo, line, ts));
            },
        };

    private static FakeProcessHost CreateEchoHost(FakeTimeProvider time) => new(
        time,
        defaultScriptFactory: _ => new FakeProcessSessionScript
        {
            ExitAfterInitialOutput = false,
            StdinResponder = static (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
        });

    private static SessionRuntime CreateRuntime(
        string tempRoot,
        string sessionId,
        IHarnessDriver driver,
        FakeProcessHost host,
        InMemorySessionStore store,
        FakeTimeProvider time,
        IPermissionPolicy? permissionPolicy = null,
        Func<SessionRuntimeOptions, SessionRuntimeOptions>? configure = null)
    {
        string workDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(workDir);
        SessionRuntimeOptions options = new()
        {
            InitialSnapshot = new SessionSnapshot
            {
                SessionId = new SessionId(sessionId),
                Provider = AgentProviderId.Claude,
                State = SessionState.AsleepIdle,
                JournalEpoch = "j1",
                UpdatedAtUtc = time.GetUtcNow(),
            },
            Driver = driver,
            ProcessHost = host,
            Journal = store,
            Registry = store,
            PermissionPolicy = permissionPolicy ?? new CompiledToolPermissionPolicy(new ToolPolicySpec(), workDir),
            WorkingDirectory = workDir,
            ConfigDirectory = Path.Combine(tempRoot, "cfg"),
            TempDirectory = Path.Combine(tempRoot, "tmp"),
            SystemPromptSnapshot = "Test prompt.",
            TimeProvider = time,
            SessionStateRootDirectory = tempRoot,
        };

        return new SessionRuntime(configure is not null ? configure(options) : options);
    }

    private static bool HasFlowKind(List<FlowControlEvent> sink, string kind)
    {
        lock (sink)
        {
            return sink.Any(f => string.Equals(f.Kind, kind, StringComparison.Ordinal));
        }
    }

    private static async Task CollectFlowEventsAsync(
        InMemorySessionStore store,
        SessionId sessionId,
        List<FlowControlEvent> sink,
        CancellationToken ct)
    {
        try
        {
            await foreach (AgentEvent evt in store.WatchAsync(sessionId, afterSequence: 0, ct).ConfigureAwait(false))
            {
                if (evt is FlowControlEvent fc)
                {
                    lock (sink)
                    {
                        sink.Add(fc);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task AwaitCanceledAsync(Task task)
    {
        try
        {
#pragma warning disable VSTHRD003 // Deliberately observing cancellation of an externally started session turn task.
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new(timeout);
        while (!predicate())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, cts.Token).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SessionRuntime_Commits_Rotated_AuthFile_On_Exit_And_Stages_On_Next_Wake()
    {
        string tempRoot = CreateTempDirectory("auth-rotate");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sessionId = new("sess-auth-rotate");
            AccountId accountId = new("acct-agy-1");
            byte[] initialToken = Encoding.UTF8.GetBytes("""{"token":{"refresh_token":"old-r"}}""");
            byte[] rotatedToken = Encoding.UTF8.GetBytes("""{"token":{"refresh_token":"new-r"}}""");

            InMemoryAccountCredentialStore credStore = new();
            credStore.Set(new AccountAuthMaterial
            {
                Provider = AgentProviderId.Claude,
                AccountId = accountId,
                Kind = AccountAuthKind.AuthFile,
                SecretBytes = initialToken,
                VersionTag = "v1",
            });
            SingleFlightOAuthRefreshCoordinator coordinator = new(credStore);

            InMemoryHarnessDriver inner = CreateScriptedDriver((lineNo, _, ts) =>
                [MakeCompletedTurn(sessionId, lineNo, $"t-{lineNo}", TurnOutcome.Success, ts)]);
            AuthFileTrackingDriver driver = new(inner, rotatedToken);

            SessionRuntime runtime = CreateRuntime(
                tempRoot, sessionId.Value, driver, CreateEchoHost(time), store, time,
                configure: o => o with
                {
                    AccountId = accountId,
                    AccountCredentialStore = credStore,
                    OAuthRefreshCoordinator = coordinator,
                });
            try
            {
                _ = await runtime.SendAsync(PromptInput.FromText("wake-1")).ConfigureAwait(false);
                await runtime.SleepAsync().ConfigureAwait(false);

                AccountAuthMaterial? committed = await credStore.ResolveAsync(AgentProviderId.Claude, accountId).ConfigureAwait(false);
                await Assert.That(committed is not null && committed.SecretBytes.Span.SequenceEqual(rotatedToken)).IsTrue();

                _ = await runtime.SendAsync(PromptInput.FromText("wake-2")).ConfigureAwait(false);
                await Assert.That(driver.LaunchedSecrets.Count).IsEqualTo(2);
                await Assert.That(driver.LaunchedSecrets[0].SequenceEqual(initialToken)).IsTrue();
                await Assert.That(driver.LaunchedSecrets[1].SequenceEqual(rotatedToken)).IsTrue();
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private sealed class AuthFileTrackingDriver(IHarnessDriver inner, byte[] rotatedBytes) : IHarnessDriver
    {
        public List<byte[]> LaunchedSecrets { get; } = [];

        public AgentProviderId ProviderId => inner.ProviderId;
        public AgentCapabilities StaticCapabilities => inner.StaticCapabilities;

        public AgentLaunchPlan PlanLaunch(HarnessStartSpec spec)
        {
            LaunchedSecrets.Add(spec.AccountAuth?.SecretBytes.ToArray() ?? []);
            return inner.PlanLaunch(spec);
        }

        public Task<IHarnessConnection> OpenConnectionAsync(
            HarnessStartSpec spec,
            ILineWriter stdin,
            IRuntimePermissionCallback permissionCallback,
            CancellationToken ct = default) =>
            inner.OpenConnectionAsync(spec, stdin, permissionCallback, ct);

        public byte[]? TryReadRefreshedAuthFile(string configDirectory, AccountAuthMaterial launchedAuth) =>
            LaunchedSecrets.Count == 1 ? rotatedBytes : null;
    }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
