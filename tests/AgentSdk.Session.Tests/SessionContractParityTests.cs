using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionContractParityTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] ExpectedErrors = ["upstream-503"];
    private static readonly string[] ExpectedCustomAllowedTools =
    [
        "ToolSearch",
        "mcp__agentsdk-worker__*",
        "mcp__assistant__*",
        "mcp__channel__*",
    ];

    [Test]
    public async Task CompiledToolPermissionPolicy_Handles_ToolDiscovery_And_SkillInvoke_FailClosed()
    {
        string workspace = CreateTempDir("policy");
        try
        {
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [], "ToolSearch", CanonicalToolKind.ToolDiscovery, expected: true).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [], "search_tool", CanonicalToolKind.ToolDiscovery, expected: true).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [], "Skill", CanonicalToolKind.SkillInvoke, expected: false).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.FileRead], [], "ToolSearch", CanonicalToolKind.ToolDiscovery, expected: false).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [ToolCapability.ToolDiscovery], "ToolSearch", CanonicalToolKind.ToolDiscovery, expected: false).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.SkillInvoke], [], "Skill", CanonicalToolKind.SkillInvoke, expected: true).ConfigureAwait(false);
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task SessionRuntime_Filters_NonText_And_Subagent_Deltas_And_Forwards_Diagnostics_And_Refusal_Fields()
    {
        string root = CreateTempDir("runtime");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(root, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateFilteredRefusalClaudeScript());

            DirectAgentClient client = CreateDirectClient(root, driver, processHost, time);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                }).ConfigureAwait(false);

                TurnResult result = await session.SendAsync(PromptInput.FromText("hi"), new SendOptions { IdempotencyKey = "k-1" }).ConfigureAwait(false);
                await AssertRefusalAndFilteredOutputAsync(result).ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task DirectAgentClient_Wires_CustomMcpServerProviders_Metadata_And_SessionOptions_To_LaunchPlan()
    {
        string root = CreateTempDir("client");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(root, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateSimpleSuccessClaudeScript());
            WorkerMcpServer mcpServer = new();
            await using (mcpServer.ConfigureAwait(false))
            {
                string extraBin = CreateTempDir("extra-bin");
                string? observedTenant = null;
                ISessionMcpServerProvider provider = DelegateSessionMcpServerProvider.FromSync((_, opts) =>
                {
                    observedTenant = opts.Metadata?.GetValueOrDefault("tenant");
                    return [new NamedCustomMcpServer { Name = "assistant", AlwaysLoad = true }];
                });

                DirectAgentClient client = CreateCustomServerClient(root, driver, processHost, mcpServer, provider, time);
                await using (client.ConfigureAwait(false))
                {
                    IAgentSession session = await client.CreateSessionAsync(CreateFullSessionOptions(root, extraBin))
                        .ConfigureAwait(false);

                    TurnResult result = await session.SendAsync(PromptInput.FromText("ping"), new SendOptions { IdempotencyKey = "k-1" }).ConfigureAwait(false);
                    await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                    await Assert.That(observedTenant).IsEqualTo("acme");
                    await AssertLaunchPlanOptionsAsync(processHost.LaunchRequests.Single().Plan, extraBin).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task DirectAgentClient_Does_Not_Leak_ProviderOptionsJson_Across_Providers()
    {
        string root = CreateTempDir("provider-opts");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            CapturingHarnessDriver claudeDriver = new(AgentProviderId.Claude);
            CapturingHarnessDriver grokDriver = new(AgentProviderId.Grok);
            FakeProcessHost processHost = new(time, _ => CreateCapturingScript());

            IAgentClient client = new DirectAgentClient(new DirectAgentClientOptions
            {
                Drivers = [claudeDriver, grokDriver],
                ProcessHost = processHost,
                SessionStateRootDirectory = Path.Combine(root, "state"),
                DefaultWorkingDirectory = Path.Combine(root, "work"),
                TimeProvider = time,
            });
            await using (client.ConfigureAwait(false))
            {
                await AssertProviderOptionsIsolationAsync(client, root, grokDriver, includeGrokOption: false).ConfigureAwait(false);
                await AssertProviderOptionsIsolationAsync(client, root, grokDriver, includeGrokOption: true).ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task SessionRuntime_Preserves_Provider_Reported_PerTurn_Cost_And_Model()
    {
        string root = CreateTempDir("cost-model");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemoryHarnessDriver driver = CreateCostAndModelDriver();
            FakeProcessHost processHost = new(time, _ => CreateEchoScript());
            DirectAgentClient client = CreateDriverClient(root, driver, processHost, time);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                }).ConfigureAwait(false);

                TurnResult r1 = await session.SendAsync(PromptInput.FromText("t1")).ConfigureAwait(false);
                await Assert.That(r1.Usage.EstimatedCostUsd).IsEqualTo(0.42m);
                await Assert.That(r1.Model).IsEqualTo("claude-sonnet-4-6");

                TurnResult r2 = await session.SendAsync(PromptInput.FromText("t2")).ConfigureAwait(false);
                await Assert.That(r2.Usage.EstimatedCostUsd).IsEqualTo(0.30m);
                await Assert.That(r2.Model).IsEqualTo("claude-opus-4-6");
                await Assert.That(session.CurrentSnapshot.TotalSpentUsd).IsEqualTo(0.72m);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    private static async Task AssertCancelledAsync(Task<TurnResult> task)
    {
        bool cancelled = false;
        try
        {
            _ = await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        await Assert.That(cancelled).IsTrue();
    }

    private static InMemoryHarnessDriver CreateCostAndModelDriver()
    {
        int turnIdx = 0;
        return CreateScriptedDriver((spec, lineNo, _, ts) =>
        {
            int idx = Interlocked.Increment(ref turnIdx);
            return
            [
                new UsageObservedEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    EventId = $"u-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t-{idx}",
                    Model = idx == 1 ? "claude-sonnet-4-6" : "unknown",
                    InputTokens = 1_000_000,
                    OutputTokens = 500_000,
                    EstimatedCostUsd = idx == 1 ? 0.42m : 0.30m,
                    IsTurnTotal = true,
                },
                new TurnEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    EventId = $"te-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t-{idx}",
                    IsCompleted = true,
                    Outcome = TurnOutcome.Success,
                    Model = idx == 1 ? null : "claude-opus-4-6",
                },
            ];
        });
    }

    [Test]
    public async Task SessionRuntime_BudgetExceeded_Returns_TurnResult_And_PerTurnCap_Allows_Subsequent_Turns()
    {
        string root = CreateTempDir("budget-per-turn");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemoryHarnessDriver driver = CreatePerTurnBudgetDriver();
            FakeProcessHost processHost = new(time, _ => CreateEchoScript());
            DirectAgentClient client = CreateDriverClient(root, driver, processHost, time);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                    MaxCostPerTurnUsd = 0.50m,
                }).ConfigureAwait(false);

                TurnResult r1 = await session.SendAsync(PromptInput.FromText("over")).ConfigureAwait(false);
                await Assert.That(r1.Outcome).IsEqualTo(TurnOutcome.BudgetExceeded);
                await Assert.That(r1.Usage.EstimatedCostUsd).IsEqualTo(0.65m);
                await Assert.That(r1.Model).IsEqualTo("claude-sonnet-4-6");
                await Assert.That(r1.NumTurns).IsEqualTo(3);
                await Assert.That(r1.Diagnostics?.Summary).IsEqualTo("cap hit");
                await Assert.That(driver.PlannedSpecs[0].MaxBudgetUsd).IsEqualTo(0.50m);

                TurnResult r2 = await session.SendAsync(PromptInput.FromText("under")).ConfigureAwait(false);
                await Assert.That(r2.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(r2.Usage.EstimatedCostUsd).IsEqualTo(0.20m);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    private static InMemoryHarnessDriver CreatePerTurnBudgetDriver()
    {
        int turnIdx = 0;
        return CreateScriptedDriver((spec, lineNo, _, ts) =>
        {
            int idx = Interlocked.Increment(ref turnIdx);
            return
            [
                new UsageObservedEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    EventId = $"u-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t-{idx}",
                    Model = "claude-sonnet-4-6",
                    InputTokens = idx == 1 ? 100UL : 50UL,
                    EstimatedCostUsd = idx == 1 ? 0.65m : 0.20m,
                    IsTurnTotal = true,
                },
                new TurnEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    EventId = $"te-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t-{idx}",
                    IsCompleted = true,
                    Outcome = TurnOutcome.Success,
                    StopReason = "end_turn",
                    NumTurns = idx == 1 ? 3 : 1,
                    Diagnostics = idx == 1 ? new TurnDiagnostics { Summary = "cap hit" } : null,
                },
            ];
        });
    }

    [Test]
    public async Task SessionRuntime_CallerCancel_And_SleepMidTurn_Detach_ActiveTurn_So_Next_Send_Succeeds()
    {
        string root = CreateTempDir("cancel-sleep");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            TaskCompletionSource enteredCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource enteredSleep = new(TaskCreationOptions.RunContinuationsAsynchronously);
            InMemoryHarnessDriver driver = CreateStallCapableDriver(enteredCancel, enteredSleep);
            FakeProcessHost processHost = new(time, _ => CreateEchoScript());
            DirectAgentClient client = CreateDriverClient(root, driver, processHost, time);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                }).ConfigureAwait(false);

                using CancellationTokenSource cts = new();
                Task<TurnResult> cancelledTurn = session.SendAsync(
                    PromptInput.FromText("slow1"),
                    new SendOptions { IdempotencyKey = "stall-cancel" },
                    cts.Token);
                await enteredCancel.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await cts.CancelAsync().ConfigureAwait(false);
                await AssertCancelledAsync(cancelledTurn).ConfigureAwait(false);

                TurnResult afterCancel = await session.SendAsync(
                    PromptInput.FromText("ok1"),
                    new SendOptions { IdempotencyKey = "after-cancel" }).ConfigureAwait(false);
                await Assert.That(afterCancel.Outcome).IsEqualTo(TurnOutcome.Success);

                Task<TurnResult> sleptTurn = session.SendAsync(
                    PromptInput.FromText("slow2"),
                    new SendOptions { IdempotencyKey = "stall-sleep" });
                await enteredSleep.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await session.SleepAsync().ConfigureAwait(false);
                await AssertCancelledAsync(sleptTurn).ConfigureAwait(false);
                await Assert.That(session.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);

                TurnResult afterSleep = await session.SendAsync(
                    PromptInput.FromText("ok2"),
                    new SendOptions { IdempotencyKey = "after-sleep" }).ConfigureAwait(false);
                await Assert.That(afterSleep.Outcome).IsEqualTo(TurnOutcome.Success);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task SessionRuntime_WarmAsync_PreSpawns_Process_To_WarmIdle_Before_First_Send()
    {
        string root = CreateTempDir("warm");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemoryHarnessDriver driver = CreateScriptedDriver((spec, lineNo, _, ts) =>
            [
                new TurnEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    EventId = $"te-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t-{lineNo}",
                    IsCompleted = true,
                    Outcome = TurnOutcome.Success,
                },
            ]);
            FakeProcessHost processHost = new(time, _ => CreateEchoScript());
            DirectAgentClient client = CreateDriverClient(root, driver, processHost, time);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                }).ConfigureAwait(false);

                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(0);
                await Assert.That(session.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);

                await session.WarmAsync().ConfigureAwait(false);
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);
                await Assert.That(session.CurrentSnapshot.State).IsEqualTo(SessionState.WarmIdle);

                await session.WarmAsync().ConfigureAwait(false);
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);

                TurnResult result = await session.SendAsync(PromptInput.FromText("hi")).ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task DirectAgentClient_Close_Evicts_Session_And_ColdAttach_Restores_Options_And_Reinvokes_McpProvider()
    {
        string root = CreateTempDir("cold-attach");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            InMemoryHarnessDriver driver = CreateScriptedDriver((spec, lineNo, _, ts) =>
            [
                new TurnEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    EventId = $"te-{lineNo}",
                    SourceTimestampUtc = ts,
                    PublishedAtUtc = ts,
                    TurnId = $"t-{lineNo}",
                    IsCompleted = true,
                    Outcome = TurnOutcome.Success,
                },
            ]);
            FakeProcessHost processHost = new(time, _ => CreateEchoScript());
            WorkerMcpServer mcpServer = new();
            await using (mcpServer.ConfigureAwait(false))
            {
                await AssertCloseEvictsAndColdAttachRestoresAsync(root, store, driver, processHost, mcpServer, time)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    private static async Task AssertCloseEvictsAndColdAttachRestoresAsync(
        string root,
        InMemorySessionStore store,
        InMemoryHarnessDriver driver,
        FakeProcessHost processHost,
        WorkerMcpServer mcpServer,
        FakeTimeProvider time)
    {
        int providerCalls = 0;
        string? observedTenant = null;
        ISessionMcpServerProvider provider = DelegateSessionMcpServerProvider.FromSync((_, opts) =>
        {
            Interlocked.Increment(ref providerCalls);
            observedTenant = opts.Metadata?.GetValueOrDefault("tenant");
            return [new NamedCustomMcpServer { Name = "assistant", AlwaysLoad = true }];
        });

        SessionId sessionId = new("sess-cold-attach");
        DirectAgentClient client1 = CreateMcpStoreClient(root, store, driver, processHost, mcpServer, provider, time);
        await using (client1.ConfigureAwait(false))
        {
            IAgentSession s1 = await client1.CreateSessionAsync(new AgentSessionOptions
            {
                SessionId = sessionId,
                WorkingDirectory = Path.Combine(root, "work"),
                ModelOverride = "claude-sonnet-4-6",
                MaxStepsPerTurn = 5,
                MaxCostPerTurnUsd = 1.25m,
                ProviderOptionsJson = new Dictionary<AgentProviderId, string> { [AgentProviderId.Claude] = """{"initial":true}""" },
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "t1" },
            }).ConfigureAwait(false);
            _ = await s1.SendAsync(PromptInput.FromText("first")).ConfigureAwait(false);
            await s1.SleepAsync().ConfigureAwait(false);
            await s1.CloseAsync().ConfigureAwait(false);

            IAgentSession afterClose = await client1.AttachSessionAsync(sessionId).ConfigureAwait(false);
            await Assert.That(ReferenceEquals(afterClose, s1)).IsFalse();
        }

        await Assert.That(providerCalls).IsGreaterThanOrEqualTo(1);
        await AssertColdAttachRestoresOptionsAsync(
            root, store, driver, processHost, mcpServer, provider, time,
            () => Volatile.Read(ref providerCalls),
            () => observedTenant).ConfigureAwait(false);
    }

    private static async Task AssertColdAttachRestoresOptionsAsync(
        string root,
        InMemorySessionStore store,
        InMemoryHarnessDriver driver,
        FakeProcessHost processHost,
        WorkerMcpServer mcpServer,
        ISessionMcpServerProvider provider,
        FakeTimeProvider time,
        Func<int> getProviderCalls,
        Func<string?> getObservedTenant)
    {
        SessionId warmColdId = new("sess-cold-reopen");
        DirectAgentClient client2 = CreateMcpStoreClient(root, store, driver, processHost, mcpServer, provider, time);
        await using (client2.ConfigureAwait(false))
        {
            await store.SaveAsync(new SessionSnapshot
            {
                SessionId = warmColdId,
                Provider = AgentProviderId.Claude,
                State = SessionState.AsleepIdle,
                JournalEpoch = "j1",
                VendorSessionId = "vendor-prev",
                UpdatedAtUtc = time.GetUtcNow(),
            }).ConfigureAwait(false);

            int callsBefore = getProviderCalls();
            AgentSessionOptions attachOptions = new()
            {
                WorkingDirectory = Path.Combine(root, "work"),
                ModelOverride = "claude-opus-4-6",
                MaxStepsPerTurn = 9,
                MaxCostPerTurnUsd = 3.5m,
                ProviderOptionsJson = new Dictionary<AgentProviderId, string> { [AgentProviderId.Claude] = """{"restored":true}""" },
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "t2" },
            };
            IAgentSession reattached = await client2.AttachSessionAsync(
                warmColdId,
                new SessionAttachOptions { SessionOptions = attachOptions }).ConfigureAwait(false);
            await Assert.That(getProviderCalls()).IsEqualTo(callsBefore + 1);
            await Assert.That(getObservedTenant()).IsEqualTo("t2");

            TurnResult res = await reattached.SendAsync(PromptInput.FromText("resume")).ConfigureAwait(false);
            await Assert.That(res.Outcome).IsEqualTo(TurnOutcome.Success);

            HarnessStartSpec resumedSpec = driver.PlannedSpecs.Last(s => s.SessionId == warmColdId);
            await Assert.That(resumedSpec.Model).IsEqualTo("claude-opus-4-6");
            await Assert.That(resumedSpec.MaxStepsPerTurn).IsEqualTo(9);
            await Assert.That(resumedSpec.MaxBudgetUsd).IsEqualTo(3.5m);
            await Assert.That(resumedSpec.ProviderOptionsJson).IsEqualTo("""{"restored":true}""");
            await Assert.That(resumedSpec.McpServers.Any(static m => string.Equals(m.Name, "assistant", StringComparison.Ordinal))).IsTrue();
        }
    }

    private static DirectAgentClient CreateMcpStoreClient(
        string root,
        InMemorySessionStore store,
        InMemoryHarnessDriver driver,
        FakeProcessHost processHost,
        WorkerMcpServer mcpServer,
        ISessionMcpServerProvider provider,
        FakeTimeProvider time) =>
        new(new DirectAgentClientOptions
        {
            Drivers = [driver],
            ProcessHost = processHost,
            Journal = store,
            Registry = store,
            McpServer = mcpServer,
            CustomMcpServerProviders = [provider],
            SessionStateRootDirectory = Path.Combine(root, "state"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
            TimeProvider = time,
        });

    private static DirectAgentClient CreateDriverClient(
        string root,
        IHarnessDriver driver,
        FakeProcessHost processHost,
        FakeTimeProvider time) =>
        new(new DirectAgentClientOptions
        {
            Drivers = [driver],
            ProcessHost = processHost,
            SessionStateRootDirectory = Path.Combine(root, "state"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
            TimeProvider = time,
        });

    private static FakeProcessSessionScript CreateEchoScript() => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = static (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
    };

    private static InMemoryHarnessDriver CreateScriptedDriver(
        Func<HarnessStartSpec, ulong, ReadOnlyMemory<byte>, DateTimeOffset, IReadOnlyList<AgentEvent>> onLine)
    {
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        driver.ConnectionOpened = (conn, stdin, _) =>
        {
            HarnessStartSpec spec = driver.PlannedSpecs[^1];
            conn.SendPromptHandler = async (_, sendKey, ct) =>
                await stdin.WriteLineAsync(Encoding.UTF8.GetBytes(sendKey), ct).ConfigureAwait(false);
            conn.LineHandler = (lineNo, line, ts, _) =>
                ValueTask.FromResult(onLine(spec, lineNo, line, ts));
        };
        return driver;
    }

    private static InMemoryHarnessDriver CreateStallCapableDriver(
        TaskCompletionSource enteredCancel,
        TaskCompletionSource enteredSleep)
    {
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        driver.ConnectionOpened = (conn, stdin, _) =>
        {
            HarnessStartSpec spec = driver.PlannedSpecs[^1];
            conn.SendPromptHandler = async (_, sendKey, ct) =>
            {
                if (string.Equals(sendKey, "stall-cancel", StringComparison.Ordinal))
                {
                    enteredCancel.TrySetResult();
                    return;
                }

                if (string.Equals(sendKey, "stall-sleep", StringComparison.Ordinal))
                {
                    enteredSleep.TrySetResult();
                    return;
                }

                await stdin.WriteLineAsync(Encoding.UTF8.GetBytes(sendKey), ct).ConfigureAwait(false);
            };
            conn.LineHandler = (lineNo, _, ts, _) =>
                ValueTask.FromResult<IReadOnlyList<AgentEvent>>(
                [
                    new TurnEvent
                    {
                        SessionId = spec.SessionId,
                        JournalEpoch = "j1",
                        AgentEpoch = spec.AgentEpoch,
                        EventId = $"te-{lineNo}",
                        SourceTimestampUtc = ts,
                        PublishedAtUtc = ts,
                        TurnId = $"t-{lineNo}",
                        IsCompleted = true,
                        Outcome = TurnOutcome.Success,
                    },
                ]);
        };
        return driver;
    }

    private static async Task AssertProviderOptionsIsolationAsync(
        IAgentClient client,
        string root,
        CapturingHarnessDriver grokDriver,
        bool includeGrokOption)
    {
        Dictionary<AgentProviderId, string> optionsMap = new()
        {
            [AgentProviderId.Claude] = """{"claudeOnly":true}""",
        };
        if (includeGrokOption)
        {
            optionsMap[AgentProviderId.Grok] = """{"grokOnly":true}""";
        }

        IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
        {
            ProviderOverride = AgentProviderId.Grok,
            WorkingDirectory = Path.Combine(root, "work"),
            SystemPromptOverride = "sys",
            ProviderOptionsJson = optionsMap,
        }).ConfigureAwait(false);

        TurnResult result = await session.SendAsync(PromptInput.FromText("hi"), new SendOptions { IdempotencyKey = $"k-{includeGrokOption}" })
            .ConfigureAwait(false);
        await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);

        HarnessStartSpec captured = grokDriver.PlannedSpecs[^1];
        if (includeGrokOption)
        {
            await Assert.That(captured.ProviderOptionsJson).IsEqualTo("""{"grokOnly":true}""");
        }
        else
        {
            await Assert.That(captured.ProviderOptionsJson).IsNull();
        }
    }

    private static async Task AssertToolDecisionAsync(
        string workspace,
        ToolCapability[] allowed,
        ToolCapability[] denied,
        string rawToolName,
        CanonicalToolKind kind,
        bool expected)
    {
        CompiledToolPermissionPolicy policy = new(
            new ToolPolicySpec { Allowed = allowed, Denied = denied },
            workspace,
            provider: AgentProviderId.Claude);
        ToolPermissionDecision decision = await policy
            .EvaluateAsync(new ToolPermissionRequest("r1", rawToolName, kind, "{}"))
            .ConfigureAwait(false);
        await Assert.That(decision.Allowed).IsEqualTo(expected);
    }

    private static async Task AssertRefusalAndFilteredOutputAsync(TurnResult result)
    {
        await Assert.That(result.ResponseText).IsEqualTo("visible answer");
        await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Refusal);
        await Assert.That(result.StopReason).IsEqualTo("refusal");
        await Assert.That(result.Errors).IsEquivalentTo(ExpectedErrors);
        await Assert.That(result.NumTurns).IsEqualTo(2);
        await Assert.That(result.DurationApiMs).IsEqualTo(88L);

        TurnDiagnostics? diagnostics = result.Diagnostics;
        await Assert.That(diagnostics).IsNotNull();
        await Assert.That(diagnostics!.Summary).IsEqualTo("Cannot comply");
        await Assert.That(diagnostics.HttpStatusCode).IsEqualTo(503);
        await Assert.That(diagnostics.ErrorType).IsEqualTo("overloaded_error");
        await Assert.That(diagnostics.ErrorOrigin).IsEqualTo("first_party");
        await Assert.That(diagnostics.ErrorCode).IsEqualTo("overloaded");
        await Assert.That(diagnostics.ProviderMetadata).IsNotNull();
        await Assert.That(diagnostics.ProviderMetadata!["subtype"]).IsEqualTo("success");
        await Assert.That(diagnostics.ProviderMetadata["terminal_reason"]).IsEqualTo("api_error");
        await Assert.That(diagnostics.ProviderMetadata["safety_stops"]).IsEqualTo("1");
    }

    private static async Task AssertLaunchPlanOptionsAsync(AgentLaunchPlan req, string extraBin)
    {
        await Assert.That(HasFlagPair(req.Arguments, "--fallback-model", "claude-fallback")).IsTrue();
        await Assert.That(HasFlagPair(req.Arguments, "--max-turns", "4")).IsTrue();
        await Assert.That(HasFlagPair(req.Arguments, "--max-budget-usd", "2.5")).IsTrue();
        await Assert.That(HasFlagPair(req.Arguments, "--tools", string.Empty)).IsTrue();
        await Assert.That(req.Environment["PATH"]).Contains(extraBin, StringComparison.Ordinal);
        await Assert.That(req.Environment["CUSTOM_KEY"]).IsEqualTo("val");
        await Assert.That(req.Environment.ContainsKey("CLAUDE_CODE_DISABLE_BACKGROUND_TASKS")).IsFalse();
        await Assert.That(req.Arguments.Any(static a => string.Equals(a, "--settings", StringComparison.Ordinal))).IsTrue();

        int allowedIdx = FindFlagIndex(req.Arguments, "--allowedTools");
        await Assert.That(allowedIdx).IsGreaterThan(0);
        string[] allowedTools = req.Arguments[allowedIdx].Split(',');
        await Assert.That(allowedTools).IsEquivalentTo(ExpectedCustomAllowedTools);

        int mcpIdx = FindFlagIndex(req.Arguments, "--mcp-config");
        await Assert.That(mcpIdx).IsGreaterThan(0);
        string mcpJson = Encoding.UTF8.GetString(req.PreLaunchFiles[req.Arguments[mcpIdx]].Span);
        await Assert.That(mcpJson).Contains("/mcp-custom/", StringComparison.Ordinal);
        await Assert.That(mcpJson).Contains("\"alwaysLoad\":true", StringComparison.Ordinal);
    }

    private static DirectAgentClient CreateDirectClient(
        string root,
        ClaudeHarnessDriver driver,
        FakeProcessHost processHost,
        FakeTimeProvider time) =>
        new(new DirectAgentClientOptions
        {
            Drivers = [driver],
            ProcessHost = processHost,
            SessionStateRootDirectory = Path.Combine(root, "state"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
            TimeProvider = time,
        });

    private static DirectAgentClient CreateCustomServerClient(
        string root,
        ClaudeHarnessDriver driver,
        FakeProcessHost processHost,
        WorkerMcpServer mcpServer,
        ISessionMcpServerProvider customServerProvider,
        FakeTimeProvider time)
    {
        InMemoryCapabilityRegistry registry = new();
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "finn",
            Version = "1.0.0",
            DisplayName = "Finn",
            Description = "Assistant",
            SystemPrompt = "sys",
            Model = new ModelIntent(ModelTier.BalancedCoding, PreferredProvider: AgentProviderId.Claude),
            Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.McpAccess] },
        });

        return new DirectAgentClient(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            McpServer = mcpServer,
            Drivers = [driver],
            ProcessHost = processHost,
            SessionStateRootDirectory = Path.Combine(root, "state"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
            TimeProvider = time,
            DefaultCustomMcpServers =
            [
                new NamedCustomMcpServer { Name = "channel", AlwaysLoad = true },
            ],
            CustomMcpServerProviders = [customServerProvider],
        });
    }

    private static AgentSessionOptions CreateFullSessionOptions(string root, string extraBin) => new()
    {
        Agent = "finn",
        WorkingDirectory = Path.Combine(root, "work"),
        FallbackModel = "claude-fallback",
        MaxStepsPerTurn = 4,
        MaxCostUsd = 2.5m,
        DisableBuiltInTools = true,
        AdditionalPathDirectories = [extraBin],
        ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal) { ["CUSTOM_KEY"] = "val" },
        DisableBackgroundTasks = false,
        ProviderOptionsJson = new Dictionary<AgentProviderId, string>
        {
            [AgentProviderId.Claude] = """{"cleanupPeriodDays":7}""",
        },
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tenant"] = "acme",
        },
    };

    private static FakeProcessSessionScript CreateFilteredRefusalClaudeScript() =>
        CreateClaudeScript(
            "vendor-s3-refusal",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"SECRET_THINKING "}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"secret\":1}"}}}""",
            """{"type":"stream_event","parent_tool_use_id":"tool-parent-1","event":{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"SUBAGENT_NOISE"}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":3,"delta":{"type":"text_delta","text":"visible answer"}}}""",
            """{"type":"assistant","parent_tool_use_id":"tool-parent-1","message":{"content":[{"type":"text","text":"SUBAGENT_FINAL"}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"stop_reason":"refusal","result":"Cannot comply","errors":["upstream-503"],"num_turns":2,"duration_ms":123,"duration_api_ms":88,"terminal_reason":"api_error","api_error_status":503,"api_error_type":"overloaded_error","api_error_origin":"first_party","api_error":"overloaded","safety_stops":1,"usage":{"input_tokens":10,"output_tokens":5}}""");

    private static FakeProcessSessionScript CreateSimpleSuccessClaudeScript() =>
        CreateClaudeScript(
            "vendor-s3-ok",
            """{"type":"result","subtype":"success","is_error":false,"stop_reason":"end_turn","duration_ms":10,"usage":{"input_tokens":5,"output_tokens":2}}""");

    private static FakeProcessSessionScript CreateCapturingScript() => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (_, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
            [FakeProcessSessionScript.Utf8("""{"ok":true}""")]),
    };

    private static FakeProcessSessionScript CreateClaudeScript(string vendorSessionId, params string[] userResponseLines) => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (line, _) =>
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(line);
            string type = doc.RootElement.GetProperty("type").GetString()!;
            if (string.Equals(type, "control_request", StringComparison.Ordinal))
            {
                string init = $$"""{"type":"system","subtype":"init","session_id":"{{vendorSessionId}}","model":"claude-test","claude_code_version":"2.1.358"}""";
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([FakeProcessSessionScript.Utf8(init)]);
            }

            if (string.Equals(type, "user", StringComparison.Ordinal))
            {
                ReadOnlyMemory<byte>[] frames = new ReadOnlyMemory<byte>[userResponseLines.Length];
                for (int i = 0; i < userResponseLines.Length; i++)
                {
                    frames[i] = FakeProcessSessionScript.Utf8(userResponseLines[i]);
                }

                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(frames);
            }

            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        },
    };

    private static bool HasFlagPair(IReadOnlyList<string> args, string flag, string value)
    {
        int valueIdx = FindFlagIndex(args, flag);
        return valueIdx > 0 && string.Equals(args[valueIdx], value, StringComparison.Ordinal);
    }

    private static int FindFlagIndex(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return -1;
    }

    private static string CreateExecutable(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static string CreateTempDir(string label)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-contract-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteSafe(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class CapturingHarnessDriver(AgentProviderId providerId) : IHarnessDriver
    {
        public AgentProviderId ProviderId { get; } = providerId;
        public List<HarnessStartSpec> PlannedSpecs { get; } = [];
        public AgentCapabilities StaticCapabilities { get; } = new(
            SupportsResume: true,
            SupportsFork: true,
            SupportsStructuredOutput: true,
            SupportsImages: true,
            SupportsAudio: true,
            SupportsReasoningEffort: true,
            SupportsHttpMcp: true,
            SupportsStdioMcp: true,
            SupportsWarmMultiTurn: true);

        public AgentLaunchPlan PlanLaunch(HarnessStartSpec spec)
        {
            PlannedSpecs.Add(spec);
            return new AgentLaunchPlan
            {
                ExecutablePath = "/bin/echo",
                Arguments = [],
                WorkingDirectory = spec.WorkingDirectory,
                Environment = new Dictionary<string, string>(StringComparer.Ordinal),
            };
        }

        public Task<IHarnessConnection> OpenConnectionAsync(
            HarnessStartSpec spec,
            ILineWriter stdin,
            IRuntimePermissionCallback permissionCallback,
            CancellationToken ct = default) =>
            Task.FromResult<IHarnessConnection>(new CapturingHarnessConnection(spec, stdin, StaticCapabilities));
    }

    private sealed class CapturingHarnessConnection(
        HarnessStartSpec spec,
        ILineWriter stdin,
        AgentCapabilities capabilities) : IHarnessConnection
    {
        private string _activeTurnId = "turn-1";
        private string _activePromptKey = "k-1";

        public string VendorSessionId => spec.VendorSessionId;
        public AgentCapabilities NegotiatedCapabilities => capabilities;
        public bool IsQuiet => true;

        public ValueTask SendPromptAsync(PromptInput prompt, string promptKey, CancellationToken ct = default)
        {
            _activePromptKey = promptKey;
            _activeTurnId = $"turn-{promptKey}";
            return stdin.WriteLineAsync(Encoding.UTF8.GetBytes("{}"), ct);
        }

        public ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
            ulong lineNumber,
            ReadOnlyMemory<byte> utf8Line,
            DateTimeOffset readAtUtc,
            CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<AgentEvent>>(
            [
                new TurnEvent
                {
                    SessionId = spec.SessionId,
                    JournalEpoch = "j1",
                    AgentEpoch = spec.AgentEpoch,
                    SourceLine = lineNumber,
                    SourceTimestampUtc = readAtUtc,
                    PublishedAtUtc = readAtUtc,
                    EventId = $"evt-{lineNumber}",
                    TurnId = _activeTurnId,
                    PromptKey = _activePromptKey,
                    IsCompleted = true,
                    Outcome = TurnOutcome.Success,
                },
            ]);

        public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exit) => [];
        public ValueTask CancelTurnAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask CloseAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
