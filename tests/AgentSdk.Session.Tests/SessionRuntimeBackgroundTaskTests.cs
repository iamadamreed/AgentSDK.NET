using System.Collections.Concurrent;
using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionRuntimeBackgroundTaskTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 2, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task UserSend_During_AutonomousTurn_Parks_And_Drains_After_Completion()
    {
        string root = CreateTempDir("bg-park-drain");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            List<string> sentPrompts = [];
            InMemoryHarnessDriver driver = CreateManualDriver(sentPrompts);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                MaxTurns = 1,
                AutonomousTurnGraceWindow = TimeSpan.FromSeconds(2),
                IdleSleepTimeout = TimeSpan.FromMinutes(1),
            });

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];

                handle.EnqueueStdoutLine("auto-start:auto-1");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn).ConfigureAwait(false);

                Task<TurnResult> parkedSend = runtime.SendAsync(PromptInput.FromText("user-after-auto"));
                await Task.Delay(50).ConfigureAwait(false);
                await Assert.That(parkedSend.IsCompleted).IsFalse();
                await Assert.That(sentPrompts.Count).IsEqualTo(0);

                // Second concurrent send must be rejected while first is parked.
                await AssertRejectsConcurrentSendAsync(runtime).ConfigureAwait(false);

                // Finish autonomous turn with usage -> should drain parked user send!
                handle.EnqueueStdoutLine("auto-usage:auto-1:0.25");
                handle.EnqueueStdoutLine("auto-end:auto-1:success");
                await WaitUntilAsync(() => sentPrompts.Count == 1).ConfigureAwait(false);

                handle.EnqueueStdoutLine("user-end:wrong-key:success"); // mismatched PromptKey ignored
                await Task.Delay(30).ConfigureAwait(false);
                await Assert.That(parkedSend.IsCompleted).IsFalse();

                string expectedKey = runtime.CurrentSnapshot.AdmittedSendKeys.Single();
                handle.EnqueueStdoutLine($"user-end:{expectedKey}:success");
                TurnResult result = await parkedSend.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(runtime.CurrentSnapshot.CompletedAutonomousTurns).IsEqualTo(1);
                await Assert.That(runtime.CurrentSnapshot.CompletedTurns).IsEqualTo(1);
                await Assert.That(runtime.CurrentSnapshot.TotalSpentUsd).IsEqualTo(0.25m);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    private static async Task AssertRejectsConcurrentSendAsync(SessionRuntime runtime)
    {
        InvalidOperationException? dupEx = null;
        try
        {
            _ = await runtime.SendAsync(PromptInput.FromText("second-user")).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            dupEx = ex;
        }

        await Assert.That(dupEx).IsNotNull();
    }

    [Test]
    public async Task UserSend_During_GraceWindow_Parks_And_Drains_On_GraceExpiry()
    {
        string root = CreateTempDir("bg-grace");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            List<string> sentPrompts = [];
            InMemoryHarnessDriver driver = CreateManualDriver(sentPrompts);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                AutonomousTurnGraceWindow = TimeSpan.FromSeconds(3),
                IdleSleepTimeout = TimeSpan.FromSeconds(1),
            });

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];

                handle.EnqueueStdoutLine("bg:t1");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.ActiveBackgroundTasks.Count == 1).ConfigureAwait(false);

                // Idle sleep must be deferred while background task is active.
                time.Advance(TimeSpan.FromSeconds(5));
                await Task.Delay(40).ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WarmIdle);

                // Completing bg task enters 3s grace window.
                handle.EnqueueStdoutLine("bg:");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.ActiveBackgroundTasks.Count == 0).ConfigureAwait(false);

                Task<TurnResult> parked = runtime.SendAsync(PromptInput.FromText("after-grace"));
                await Task.Delay(50).ConfigureAwait(false);
                await Assert.That(sentPrompts.Count).IsEqualTo(0);

                // Advance past grace expiry -> parked send drains.
                time.Advance(TimeSpan.FromSeconds(3));
                await WaitUntilAsync(() => sentPrompts.Count == 1).ConfigureAwait(false);

                string sendKey = runtime.CurrentSnapshot.AdmittedSendKeys.Single();
                handle.EnqueueStdoutLine($"user-end:{sendKey}:success");
                TurnResult result = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task Probe2C_UserSend_While_BackgroundTask_Active_Dispatches_Immediately_And_HoldTimeout_Sleeps()
    {
        string root = CreateTempDir("bg-probe2c");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            List<string> sentPrompts = [];
            InMemoryHarnessDriver driver = CreateManualDriver(sentPrompts);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                BackgroundTaskHoldTimeout = TimeSpan.FromSeconds(10),
                AutonomousTurnGraceWindow = TimeSpan.FromSeconds(2),
                IdleSleepTimeout = TimeSpan.FromSeconds(1),
            });

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];

                handle.EnqueueStdoutLine("bg:task-1");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.ActiveBackgroundTasks.Count == 1).ConfigureAwait(false);

                time.Advance(TimeSpan.FromSeconds(4)); // 4s into hold deadline
                Task<TurnResult> immediate = runtime.SendAsync(PromptInput.FromText("probe-2c"));
                await WaitUntilAsync(() => sentPrompts.Count == 1).ConfigureAwait(false);

                time.Advance(TimeSpan.FromSeconds(2)); // 6s total; hold paused during user turn
                string sendKey = runtime.CurrentSnapshot.AdmittedSendKeys.Single();
                handle.EnqueueStdoutLine($"user-end:{sendKey}:success");
                TurnResult result = await immediate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(runtime.CurrentSnapshot.ActiveBackgroundTasks.Count).IsEqualTo(1);

                // Remaining 4s (not 10s!) triggers hold timeout.
                time.Advance(TimeSpan.FromSeconds(4));
                await WaitUntilAsync(() =>
                    runtime.CurrentSnapshot.State == SessionState.AsleepIdle
                    && string.Equals(runtime.CurrentSnapshot.SleepReason, "background_task_hold_timeout", StringComparison.Ordinal))
                    .ConfigureAwait(false);

                IReadOnlyList<AgentEvent> events = await store.ReadRangeAsync(runtime.Id).ConfigureAwait(false);
                await Assert.That(events.OfType<NoticeEvent>().Any(n => string.Equals(n.Code, "watchdog.background_task_hold_timeout", StringComparison.Ordinal))).IsTrue();
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task Cancel_Of_Parked_Send_Does_Not_Kill_Process_Or_Interrupt_AutonomousTurn()
    {
        string root = CreateTempDir("bg-cancel-parked");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            List<string> sentPrompts = [];
            InMemoryHarnessDriver driver = CreateManualDriver(sentPrompts);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time);

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];
                handle.EnqueueStdoutLine("auto-start:auto-c");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn).ConfigureAwait(false);

                using CancellationTokenSource cts = new();
                Task<TurnResult> parked = runtime.SendAsync(PromptInput.FromText("cancel-me"), ct: cts.Token);
                await Task.Delay(50).ConfigureAwait(false);

                await cts.CancelAsync().ConfigureAwait(false);
                OperationCanceledException? cancelEx = null;
                try
                {
                    _ = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    cancelEx = ex;
                }

                await Assert.That(cancelEx).IsNotNull();
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.RunningTurn);
                await Assert.That(runtime.CurrentSnapshot.ActiveProcess).IsNotNull();

                handle.EnqueueStdoutLine("auto-end:auto-c:success");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.WarmIdle).ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.CompletedAutonomousTurns).IsEqualTo(1);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task Explicit_Sleep_Detaches_AutonomousTurn_And_Fails_ParkedSend()
    {
        string root = CreateTempDir("bg-explicit-sleep");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            InMemoryHarnessDriver driver = CreateManualDriver([]);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time);

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];
                handle.EnqueueStdoutLine("auto-start:auto-s");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn).ConfigureAwait(false);

                Task<TurnResult> parked = runtime.SendAsync(PromptInput.FromText("blocked-by-sleep"));
                await Task.Delay(50).ConfigureAwait(false);

                await runtime.SleepAsync().ConfigureAwait(false);
                OperationCanceledException? sleepEx = null;
                try
                {
                    _ = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    sleepEx = ex;
                }

                await Assert.That(sleepEx).IsNotNull();
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
                await Assert.That(runtime.CurrentSnapshot.SleepReason).IsEqualTo("explicit");
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task MaxProcessUptime_Defers_During_BackgroundTasks_And_Recycles_After_Grace()
    {
        string root = CreateTempDir("bg-uptime");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            InMemoryHarnessDriver driver = CreateManualDriver([]);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                MaxProcessUptime = TimeSpan.FromSeconds(5),
                AutonomousTurnGraceWindow = TimeSpan.FromSeconds(2),
                BackgroundTaskHoldTimeout = TimeSpan.FromMinutes(1),
            });

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];

                handle.EnqueueStdoutLine("bg:long-bg");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.ActiveBackgroundTasks.Count == 1).ConfigureAwait(false);

                time.Advance(TimeSpan.FromSeconds(6)); // past MaxProcessUptime
                await runtime.WarmAsync().ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WarmIdle);

                handle.EnqueueStdoutLine("bg:");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.ActiveBackgroundTasks.Count == 0).ConfigureAwait(false);

                await runtime.WarmAsync().ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.WarmIdle);

                time.Advance(TimeSpan.FromSeconds(2)); // grace expires -> deferred uptime recycle executes
                await WaitUntilAsync(() =>
                    runtime.CurrentSnapshot.State == SessionState.AsleepIdle
                    && string.Equals(runtime.CurrentSnapshot.SleepReason, "max_process_uptime", StringComparison.Ordinal))
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task AutonomousTurn_BudgetExhaustion_Recycles_And_Fails_ParkedSend_With_BudgetExceeded()
    {
        string root = CreateTempDir("bg-auto-budget");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            InMemoryHarnessDriver driver = CreateManualDriver([]);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                MaxCostUsd = 1.00m,
            });

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle handle = host.LaunchedHandles[^1];
                handle.EnqueueStdoutLine("auto-start:auto-b");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn).ConfigureAwait(false);

                Task<TurnResult> parked = runtime.SendAsync(PromptInput.FromText("over-budget"));
                await Task.Delay(50).ConfigureAwait(false);

                handle.EnqueueStdoutLine("auto-usage:auto-b:1.25");
                handle.EnqueueStdoutLine("auto-end:auto-b:success");

                BudgetExceededException? budgetEx = null;
                try
                {
                    _ = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (BudgetExceededException ex)
                {
                    budgetEx = ex;
                }

                await Assert.That(budgetEx).IsNotNull();
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
                await Assert.That(runtime.CurrentSnapshot.SleepReason).IsEqualTo("budget_exceeded");
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task AutonomousTurn_PerTurnCap_Recycles_And_ParkedSend_Runs_On_FreshProcess()
    {
        string root = CreateTempDir("bg-auto-perturn");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            List<string> sentPrompts = [];
            InMemoryHarnessDriver driver = CreateManualDriver(sentPrompts);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                MaxCostPerTurnUsd = 0.50m,
            });

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle first = host.LaunchedHandles[^1];
                first.EnqueueStdoutLine("auto-start:auto-pt");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn).ConfigureAwait(false);

                Task<TurnResult> parked = runtime.SendAsync(PromptInput.FromText("fresh-proc"));
                await Task.Delay(50).ConfigureAwait(false);

                first.EnqueueStdoutLine("auto-usage:auto-pt:0.60");
                first.EnqueueStdoutLine("auto-end:auto-pt:success");

                await WaitUntilAsync(() => host.LaunchedHandles.Count == 2 && sentPrompts.Count == 1).ConfigureAwait(false);
                string sendKey = runtime.CurrentSnapshot.AdmittedSendKeys.Single();
                host.LaunchedHandles[^1].EnqueueStdoutLine($"user-end:{sendKey}:success");

                TurnResult result = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task ProcessExit_During_AutonomousTurn_Detaches_And_Drains_ParkedSend()
    {
        string root = CreateTempDir("bg-crash-drain");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            List<string> sentPrompts = [];
            InMemoryHarnessDriver driver = CreateManualDriver(sentPrompts);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());
            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time);

            await using (runtime.ConfigureAwait(false))
            {
                await runtime.WarmAsync().ConfigureAwait(false);
                ScriptedProcessHandle first = host.LaunchedHandles[^1];
                first.EnqueueStdoutLine("auto-start:auto-crash");
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn).ConfigureAwait(false);

                Task<TurnResult> parked = runtime.SendAsync(PromptInput.FromText("after-crash"));
                await Task.Delay(50).ConfigureAwait(false);

                first.Complete(exitCode: 137, reason: ProcessExitReason.Crash, stderrTail: "boom");

                await WaitUntilAsync(() => host.LaunchedHandles.Count == 2 && sentPrompts.Count == 1).ConfigureAwait(false);
                string sendKey = runtime.CurrentSnapshot.AdmittedSendKeys.Single();
                host.LaunchedHandles[^1].EnqueueStdoutLine($"user-end:{sendKey}:success");

                TurnResult result = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task ComputeMaxBudgetUsd_Throws_When_Lifetime_Budget_Exhausted_And_Computes_Min_Otherwise()
    {
        string root = CreateTempDir("budget-calc");
        try
        {
            SessionRuntimeOptions opts = CreateRuntimeOptions(
                root,
                new InMemoryHarnessDriver(AgentProviderId.Claude),
                new FakeProcessHost(TimeProvider.System, _ => CreatePersistentScript()),
                new InMemorySessionStore(),
                TimeProvider.System) with
            {
                MaxCostUsd = 2.00m,
                MaxCostPerTurnUsd = 0.75m,
            };

            SessionSnapshot underBudget = opts.InitialSnapshot with { TotalSpentUsd = 1.60m };
            decimal? remaining = SessionProcessSupervisor.ComputeMaxBudgetUsd(opts, underBudget);
            await Assert.That(remaining).IsEqualTo(0.40m);

            SessionSnapshot exhausted = opts.InitialSnapshot with { TotalSpentUsd = 2.00m };
            BudgetExceededException? ex = null;
            try
            {
                _ = SessionProcessSupervisor.ComputeMaxBudgetUsd(opts, exhausted);
            }
            catch (BudgetExceededException caught)
            {
                ex = caught;
            }

            await Assert.That(ex).IsNotNull();
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task Handshake_IOException_Throws_AgentStartupException_With_ExitCode_And_Redacted_Stderr()
    {
        string root = CreateTempDir("handshake-startup-ex");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            InMemoryHarnessDriver driver = new(AgentProviderId.Claude)
            {
                ConnectionOpened = (_, _, _) => throw new IOException("pipe broken"),
            };
            FakeProcessHost host = new(time, _ => new FakeProcessSessionScript
            {
                ExitAfterInitialOutput = true,
                ExitCode = 42,
                ExitReason = ProcessExitReason.NonZeroExit,
                InitialStderrLines = ["fatal auth Bearer sk-secret-value-12345678901234567890"],
            });

            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time);
            await using (runtime.ConfigureAwait(false))
            {
                AgentStartupException? startupEx = null;
                try
                {
                    await runtime.WarmAsync().ConfigureAwait(false);
                }
                catch (AgentStartupException ex)
                {
                    startupEx = ex;
                }

                await Assert.That(startupEx).IsNotNull();
                await Assert.That(startupEx!.Message).Contains("42");
                await Assert.That(startupEx.Message).Contains("NonZeroExit");
                await Assert.That(startupEx.Message).Contains("[REDACTED]");
                await Assert.That(startupEx.Message).DoesNotContain("sk-secret-value");
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task LaunchNewProcess_Releases_Admission_And_Circuit_Leases_When_PlanLaunch_Throws()
    {
        string root = CreateTempDir("lease-leak");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            CountingAdmissionController admission = new();
            CountingCircuitBreaker breaker = new();
            InMemoryHarnessDriver driver = new(AgentProviderId.Claude)
            {
                LaunchPlanFactory = _ => throw new InvalidOperationException("bad launch plan"),
            };
            FakeProcessHost host = new(time, _ => CreatePersistentScript());

            SessionRuntime runtime = CreateRuntime(root, driver, host, store, time, opt => opt with
            {
                AdmissionController = admission,
                CrashLoopBreaker = breaker,
            });
            await using (runtime.ConfigureAwait(false))
            {
                InvalidOperationException? caught = null;
                try
                {
                    await runtime.WarmAsync().ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    caught = ex;
                }

                await Assert.That(caught).IsNotNull();
                await Assert.That(admission.ActiveSlots).IsEqualTo(0);
                await Assert.That(breaker.RecordedCount).IsEqualTo(2); // session + provider
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task DirectAgentClient_Unshadows_ServerLevel_Mcp_Handlers_And_Forwards_OnVolatileEvent()
    {
        string root = CreateTempDir("mcp-unshadow");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemoryArtifactStore serverArtifacts = new(time);
            RecordingMcpServerHandlers serverHandlers = new();
            WorkerMcpServer mcpServer = new(
                artifactStore: serverArtifacts,
                collaborationHandler: serverHandlers,
                subagentHandler: serverHandlers,
                humanGateHandler: serverHandlers);

            ConcurrentQueue<AgentEvent> volatileEvents = new();
            InMemoryHarnessDriver driver = CreateManualDriver([]);
            FakeProcessHost host = new(time, _ => CreatePersistentScript());

            DirectAgentClient defaultStoreClient = new(new DirectAgentClientOptions
            {
                Drivers = [driver],
                ProcessHost = host,
                McpServer = mcpServer,
                TimeProvider = time,
                SessionStateRootDirectory = Path.Combine(root, "sessions"),
                DefaultWorkingDirectory = Path.Combine(root, "work"),
                OnVolatileEvent = (_, evt) => volatileEvents.Enqueue(evt),
            });

            await using (defaultStoreClient.ConfigureAwait(false))
            {
                IAgentSession session = await defaultStoreClient.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                }).ConfigureAwait(false);

                await session.WarmAsync().ConfigureAwait(false);
                host.LaunchedHandles[^1].EnqueueStdoutLine("delta:hello-live");
                await WaitUntilAsync(() => !volatileEvents.IsEmpty).ConfigureAwait(false);
                await Assert.That(mcpServer.HasArtifactStore).IsTrue();
                await Assert.That(mcpServer.HasCollaborationHandler).IsTrue();
                await Assert.That(mcpServer.HasHumanGateHandler).IsTrue();
                await Assert.That(mcpServer.HasSubagentHandler).IsTrue();
            }

            await VerifyExplicitArtifactStoreClientAsync(root, driver, host, mcpServer, time, volatileEvents).ConfigureAwait(false);
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    private static async Task VerifyExplicitArtifactStoreClientAsync(
        string root,
        InMemoryHarnessDriver driver,
        FakeProcessHost host,
        WorkerMcpServer mcpServer,
        FakeTimeProvider time,
        ConcurrentQueue<AgentEvent> volatileEvents)
    {
        InMemoryArtifactStore explicitStore = new(time);
        DirectAgentClient explicitStoreClient = new(new DirectAgentClientOptions
        {
            Drivers = [driver],
            ProcessHost = host,
            McpServer = mcpServer,
            ArtifactStore = explicitStore,
            TimeProvider = time,
            SessionStateRootDirectory = Path.Combine(root, "sessions-2"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
        });

        await using (explicitStoreClient.ConfigureAwait(false))
        {
            IAgentSession session = await explicitStoreClient.CreateSessionAsync(new AgentSessionOptions
            {
                WorkingDirectory = Path.Combine(root, "work"),
                SystemPromptOverride = "sys",
            }).ConfigureAwait(false);

            await session.WarmAsync().ConfigureAwait(false);
            await Assert.That(volatileEvents.Any(e => e is ContentDeltaEvent d && string.Equals(d.DeltaText, "hello-live", StringComparison.Ordinal))).IsTrue();
        }
    }

    private static InMemoryHarnessDriver CreateManualDriver(List<string> sentPrompts)
    {
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        driver.ConnectionOpened = (conn, _, _) =>
        {
            HarnessStartSpec spec = driver.PlannedSpecs[^1];
            conn.SendPromptHandler = (prompt, _, _) =>
            {
                sentPrompts.Add(prompt.CombinedText);
                return ValueTask.CompletedTask;
            };
            conn.LineHandler = (lineNo, lineBytes, ts, _) =>
            {
                string text = Encoding.UTF8.GetString(lineBytes.Span);
                return ValueTask.FromResult(ParseControlLine(spec, lineNo, text, ts));
            };
        };
        return driver;
    }

    private static IReadOnlyList<AgentEvent> ParseControlLine(
        HarnessStartSpec spec,
        ulong lineNo,
        string text,
        DateTimeOffset ts)
    {
        string[] parts = text.Split(':');
        return parts[0] switch
        {
            "bg" => [BuildBgEvent(spec, lineNo, parts, ts)],
            "auto-start" => [BuildTurnEvent(spec, lineNo, parts[1], promptKey: null, isCompleted: false, TurnOrigin.Autonomous, ts)],
            "auto-usage" => [BuildUsageEvent(spec, lineNo, parts[1], parts[2], ts)],
            "auto-end" => [BuildTurnEvent(spec, lineNo, parts[1], promptKey: null, isCompleted: true, TurnOrigin.Autonomous, ts)],
            "user-end" => [BuildTurnEvent(spec, lineNo, $"ut-{lineNo}", parts[1], isCompleted: true, TurnOrigin.User, ts)],
            "delta" => [BuildDeltaEvent(spec, lineNo, parts[1])],
            _ => [],
        };
    }

    private static BackgroundTasksChangedEvent BuildBgEvent(HarnessStartSpec spec, ulong lineNo, string[] parts, DateTimeOffset ts) => new()
    {
        SessionId = spec.SessionId,
        JournalEpoch = "j1",
        AgentEpoch = spec.AgentEpoch,
        EventId = $"bg-{lineNo}",
        SourceTimestampUtc = ts,
        PublishedAtUtc = ts,
        ActiveTasks = parts.Length < 2 || string.IsNullOrEmpty(parts[1])
            ? []
            : [new BackgroundTaskInfo { TaskId = parts[1], Status = BackgroundTaskStatus.Running }],
    };

    private static TurnEvent BuildTurnEvent(
        HarnessStartSpec spec,
        ulong lineNo,
        string turnId,
        string? promptKey,
        bool isCompleted,
        TurnOrigin origin,
        DateTimeOffset ts) => new()
        {
            SessionId = spec.SessionId,
            JournalEpoch = "j1",
            AgentEpoch = spec.AgentEpoch,
            EventId = $"te-{lineNo}",
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
            TurnId = turnId,
            PromptKey = promptKey,
            IsCompleted = isCompleted,
            Outcome = TurnOutcome.Success,
            Origin = origin,
        };

    private static UsageObservedEvent BuildUsageEvent(HarnessStartSpec spec, ulong lineNo, string turnId, string costText, DateTimeOffset ts) => new()
    {
        SessionId = spec.SessionId,
        JournalEpoch = "j1",
        AgentEpoch = spec.AgentEpoch,
        EventId = $"au-{lineNo}",
        SourceTimestampUtc = ts,
        PublishedAtUtc = ts,
        TurnId = turnId,
        Model = "claude-test",
        InputTokens = 10,
        OutputTokens = 5,
        EstimatedCostUsd = decimal.Parse(costText, System.Globalization.CultureInfo.InvariantCulture),
        IsTurnTotal = true,
    };

    private static ContentDeltaEvent BuildDeltaEvent(HarnessStartSpec spec, ulong lineNo, string text) => new()
    {
        SessionId = spec.SessionId,
        JournalEpoch = "j1",
        AgentEpoch = spec.AgentEpoch,
        EventId = $"d-{lineNo}",
        ItemId = "item-1",
        ByteOffset = 0,
        DeltaText = text,
        Kind = ContentDeltaKind.Text,
    };

    private static FakeProcessSessionScript CreatePersistentScript() => new()
    {
        ExitAfterInitialOutput = false,
    };

    private static SessionRuntime CreateRuntime(
        string root,
        IHarnessDriver driver,
        IProcessHost host,
        InMemorySessionStore store,
        TimeProvider time,
        Func<SessionRuntimeOptions, SessionRuntimeOptions>? configure = null)
    {
        SessionRuntimeOptions opts = CreateRuntimeOptions(root, driver, host, store, time);
        return new SessionRuntime(configure is null ? opts : configure(opts));
    }

    private static SessionRuntimeOptions CreateRuntimeOptions(
        string root,
        IHarnessDriver driver,
        IProcessHost host,
        InMemorySessionStore store,
        TimeProvider time)
    {
        string workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(workDir);
        return new SessionRuntimeOptions
        {
            InitialSnapshot = new SessionSnapshot
            {
                SessionId = new SessionId($"sess-{Guid.NewGuid():N}"),
                Provider = AgentProviderId.Claude,
                State = SessionState.AsleepIdle,
                UpdatedAtUtc = BaseTime,
            },
            Driver = driver,
            ProcessHost = host,
            Journal = store,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(
                new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
                workDir),
            WorkingDirectory = workDir,
            ConfigDirectory = Path.Combine(root, "config"),
            TempDirectory = Path.Combine(root, "tmp"),
            SystemPromptSnapshot = "sys",
            TimeProvider = time,
        };
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(15).ConfigureAwait(false);
        }

        throw new TimeoutException("Condition was not satisfied within timeout.");
    }

    private static string CreateTempDir(string suffix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-bg-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteSafe(string path)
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

    private sealed class CountingAdmissionController : IHostAdmissionController
    {
        private int _activeSlots;
        public int ActiveSlots => Volatile.Read(ref _activeSlots);

        public ValueTask<AdmissionDecision> TryAdmitProcessAsync(
            string workingDirectory,
            string? tempDirectory,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _activeSlots);
            return ValueTask.FromResult(new AdmissionDecision(Admitted: true));
        }

        public void ReleaseProcessSlot()
        {
            Interlocked.Decrement(ref _activeSlots);
        }
    }

    private sealed class CountingCircuitBreaker : ICrashLoopBreaker
    {
        private int _recorded;
        public int RecordedCount => Volatile.Read(ref _recorded);

        public bool TryAcquireAttempt(string key, out CircuitLease? lease, out DateTimeOffset? retryAtUtc)
        {
            lease = new CircuitLease(key, 1, DateTimeOffset.UtcNow, IsHalfOpenProbe: false);
            retryAtUtc = null;
            return true;
        }

        public void RecordOutcome(CircuitLease lease, bool succeeded, bool isFastCrash, bool countsAsFailure)
        {
            Interlocked.Increment(ref _recorded);
        }

        public CircuitState GetState(string key) => CircuitState.Closed;
    }

    private sealed class RecordingMcpServerHandlers :
        ICollaborationBusHandler,
        ISubagentBusHandler,
        IHumanGateBusHandler
    {
        public Task<CollaborationMessageResult> SendMessageAsync(SessionId fromSession, string recipient, string content, bool urgent, CancellationToken ct = default) =>
            Task.FromResult(new CollaborationMessageResult("delivered", "m1", 5));
        public Task<IReadOnlyList<InboxMessageItem>> ReadInboxAsync(SessionId sessionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<InboxMessageItem>>([]);
        public Task<BroadcastStatusResult> BroadcastStatusAsync(SessionId sessionId, string status, string summary, int? progressPct = null, CancellationToken ct = default) =>
            Task.FromResult(new BroadcastStatusResult("ok", DateTimeOffset.UtcNow));
        public Task<SpawnSubagentResult> SpawnSubagentAsync(SessionId parentSessionId, SpawnSubagentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new SpawnSubagentResult("r1", "c1"));
        public Task<ForkSubagentResult> ForkSubagentAsync(SessionId parentSessionId, string branchName, string taskPrompt, CancellationToken ct = default) =>
            Task.FromResult(new ForkSubagentResult("c1"));
        public Task<ParallelSpawnResult> SpawnParallelAsync(SessionId parentSessionId, IReadOnlyList<ParallelTaskSpec> tasks, string joinPolicy, int? quorum, CancellationToken ct = default) =>
            Task.FromResult(new ParallelSpawnResult("g1", []));
        public Task<string> AwaitSubagentsAsync(SessionId parentSessionId, IReadOnlyList<string> childIds, CancellationToken ct = default) =>
            Task.FromResult("ok");
        public Task<HumanGateYieldResult> AskHumanAsync(SessionId sessionId, string question, IReadOnlyList<HumanQuestionOption>? options, bool allowFreeText, CancellationToken ct = default) =>
            Task.FromResult(new HumanGateYieldResult("i1", "wait"));
        public Task<HumanGateYieldResult> SubmitPlanAsync(SessionId sessionId, string title, string planMarkdown, string? taskDagJson, CancellationToken ct = default) =>
            Task.FromResult(new HumanGateYieldResult("i2", "wait"));
        public Task<HumanGateYieldResult> RequestApprovalAsync(SessionId sessionId, string action, string detailsJson, CancellationToken ct = default) =>
            Task.FromResult(new HumanGateYieldResult("i3", "wait"));
    }
}
