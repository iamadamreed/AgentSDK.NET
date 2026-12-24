using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Testing;
using AgentSdk.Worker;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsWorkerAndClientEndToEndTests
{
    [Test]
    public async Task NatsAgentClient_And_AgentWorkerService_Complete_Full_Session_Lifecycle()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            WorkerId workerId = new("w-e2e-1");
            ServiceProvider sp = await BuildAndStartWorkerAsync(tempRoot, workerId, maxConcurrency: 2, enableRpc: true, executor: null).ConfigureAwait(false);
            await using (sp.ConfigureAwait(false))
            {
                AgentWorkerService worker = sp.GetRequiredService<AgentWorkerService>();
                try
                {
                    await VerifyFullSessionLifecycleAsync(sp.GetRequiredService<IAgentClient>(), workerId, tempRoot).ConfigureAwait(false);
                }
                finally
                {
                    await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Parent_Yield_And_Hibernate_Runs_Child_On_Single_Slot_Worker_Without_Deadlock()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            ServiceProvider sp = await BuildAndStartWorkerAsync(tempRoot, new WorkerId("w-one-slot"), maxConcurrency: 1, enableRpc: true, executor: null).ConfigureAwait(false);
            await using (sp.ConfigureAwait(false))
            {
                AgentWorkerService worker = sp.GetRequiredService<AgentWorkerService>();
                try
                {
                    await VerifySingleSlotYieldAndChildAsync(sp.GetRequiredService<IAgentClient>(), tempRoot).ConfigureAwait(false);
                }
                finally
                {
                    await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task AddAgentWorker_Forwards_AccountCredentialStore_To_Worker_Sessions()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            HarnessStartSpec? observedSpec = null;
            ServiceProvider sp = await BuildAndStartCredentialWorkerAsync(
                tempRoot,
                spec => observedSpec = spec).ConfigureAwait(false);
            await using (sp.ConfigureAwait(false))
            {
                AgentWorkerService worker = sp.GetRequiredService<AgentWorkerService>();
                try
                {
                    IAgentClient client = sp.GetRequiredService<IAgentClient>();
                    await client.RunAsync(new AgentRunRequest
                    {
                        Session = new AgentSessionOptions
                        {
                            WorkingDirectory = tempRoot,
                            ProviderOverride = AgentProviderId.Claude,
                            AccountId = new AccountId("main"),
                        },
                        Prompt = PromptInput.FromText("ping"),
                        CloseAfterRun = true,
                    }).ConfigureAwait(false);

                    await Assert.That(observedSpec).IsNotNull();
                    await Assert.That(observedSpec!.AccountId).IsEqualTo(new AccountId("main"));
                    await Assert.That(observedSpec.AccountAuth).IsNotNull();
                    await Assert.That(observedSpec.AccountAuth!.Kind).IsEqualTo(AccountAuthKind.StaticOAuthToken);
                }
                finally
                {
                    await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task<ServiceProvider> BuildAndStartCredentialWorkerAsync(
        string tempRoot,
        Action<HarnessStartSpec> onOpened)
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        string prefix = $"cred{Guid.NewGuid():N}"[..10];
        FakeProcessHost processHost = new(TimeProvider.System, _ => CreateEchoProcessScript());

        InMemoryAccountCredentialStore credentialStore = new();
        credentialStore.Set(new AccountAuthMaterial
        {
            Provider = AgentProviderId.Claude,
            AccountId = new AccountId("main"),
            Kind = AccountAuthKind.StaticOAuthToken,
            SecretBytes = Encoding.UTF8.GetBytes("tok-test"),
        });

        InMemoryHarnessDriver driver = CreateEchoDriver(AgentProviderId.Claude);
        Action<InMemoryHarnessConnection, ILineWriter, IRuntimePermissionCallback>? innerOpened = driver.ConnectionOpened;
        driver.ConnectionOpened = (connection, stdin, permissions) =>
        {
            onOpened(connection.Spec);
            innerOpened?.Invoke(connection, stdin, permissions);
        };

        ServiceCollection services = new();
        services.AddSingleton<IProcessHost>(processHost);
        services.AddSingleton<IAccountCredentialStore>(credentialStore);
        services.AddAgentSdk(opts => opts.RegisterLocalProcessHost = false);
        services.AddHarnessDriver(_ => driver);
        services.AddAgentNats(opts =>
        {
            opts.Url = broker.Url;
            opts.SubjectPrefix = prefix;
            opts.Storage = StreamStorage.Memory;
            opts.Replicas = 1;
            opts.UseNatsAgentClient = true;
        });
        services.AddAgentWorker(opts =>
        {
            opts.WorkerId = new WorkerId("w-cred-1");
            opts.Profile = "test";
            opts.Os = "linux";
            opts.ToolchainsToProbe = [];
            opts.MaxConcurrency = 2;
            opts.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
            opts.HeartbeatTtl = TimeSpan.FromSeconds(10);
            opts.BundleCacheRootDirectory = Path.Combine(tempRoot, "bundles");
            opts.WorkingDirectoryRoot = tempRoot;
            opts.EnableSessionRpcServer = true;
            opts.EnableWorkQueueConsumer = false;
        });

        ServiceProvider sp = services.BuildServiceProvider();
        await sp.GetRequiredService<AgentWorkerService>().StartAsync(CancellationToken.None).ConfigureAwait(false);
        return sp;
    }

    [Test]
    public async Task Graceful_Drain_Waits_For_Active_Work_Item_And_Removes_Worker_Heartbeat()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            WorkerId workerId = new("w-drain");
            TaskCompletionSource workStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource allowFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool workCompleted = false;
            IWorkItemExecutor executor = new DelegateWorkItemExecutor(async (lease, ct) =>
            {
                workStarted.TrySetResult();
                await allowFinish.Task.WaitAsync(ct).ConfigureAwait(false);
                workCompleted = true;
                return new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true);
            });

            ServiceProvider sp = await BuildAndStartWorkerAsync(tempRoot, workerId, maxConcurrency: 1, enableRpc: false, executor).ConfigureAwait(false);
            await using (sp.ConfigureAwait(false))
            {
                await VerifyGracefulDrainAsync(sp, workerId, workStarted, allowFinish, () => workCompleted).ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task<ServiceProvider> BuildAndStartWorkerAsync(
        string tempRoot,
        WorkerId workerId,
        int maxConcurrency,
        bool enableRpc,
        IWorkItemExecutor? executor)
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        string prefix = $"e2e{Guid.NewGuid():N}"[..10];
        FakeProcessHost processHost = new(TimeProvider.System, _ => CreateEchoProcessScript());

        ServiceCollection services = new();
        services.AddSingleton<IProcessHost>(processHost);
        services.AddAgentSdk(opts => opts.RegisterLocalProcessHost = false);
        if (executor is null)
        {
            services.AddHarnessDriver(_ => CreateEchoDriver(AgentProviderId.Claude));
        }
        else
        {
            services.AddSingleton(executor);
        }

        services.AddAgentNats(opts =>
        {
            opts.Url = broker.Url;
            opts.SubjectPrefix = prefix;
            opts.Storage = StreamStorage.Memory;
            opts.Replicas = 1;
            opts.UseNatsAgentClient = true;
        });
        services.AddAgentWorker(opts =>
        {
            opts.WorkerId = workerId;
            opts.Profile = "test";
            opts.Os = "linux";
            opts.ToolchainsToProbe = [];
            opts.MaxConcurrency = maxConcurrency;
            opts.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
            opts.HeartbeatTtl = TimeSpan.FromSeconds(10);
            opts.PollInterval = TimeSpan.FromMilliseconds(50);
            opts.DrainTimeout = TimeSpan.FromSeconds(5);
            opts.BundleCacheRootDirectory = Path.Combine(tempRoot, "bundles");
            opts.WorkingDirectoryRoot = Path.Combine(tempRoot, "work");
            opts.EnableHolderSupervision = false;
            opts.EnableSessionRpcServer = enableRpc;
            opts.EnableWorkQueueConsumer = true;
        });

        ServiceProvider sp = services.BuildServiceProvider();
        await sp.GetRequiredService<NatsFabricProvisioner>().ProvisionAsync().ConfigureAwait(false);
        await sp.GetRequiredService<AgentWorkerService>().StartAsync(CancellationToken.None).ConfigureAwait(false);
        return sp;
    }

    private static async Task VerifyFullSessionLifecycleAsync(IAgentClient client, WorkerId workerId, string tempRoot)
    {
        await Assert.That(client).IsTypeOf<NatsAgentClient>();
        IReadOnlyList<WorkerNodeInfo> workers = await client.ListWorkersAsync().ConfigureAwait(false);
        await Assert.That(workers.Any(w => w.WorkerId == workerId)).IsTrue();

        IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
        {
            WorkingDirectory = Path.Combine(tempRoot, "work", "s1"),
        }).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            TurnResult turn = await session.SendAsync(PromptInput.FromText("hello distributed world")).ConfigureAwait(false);
            await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Success);

            List<AgentEvent> streamed = [];
            await foreach (AgentEvent evt in session.StreamTurnAsync(PromptInput.FromText("second turn")).ConfigureAwait(false))
            {
                streamed.Add(evt);
            }

            await Assert.That(streamed.Count).IsGreaterThan(0);

            await VerifyAttachReplaySleepAndForkAsync(client, session).ConfigureAwait(false);
        }
    }

    private static async Task VerifyAttachReplaySleepAndForkAsync(IAgentClient client, IAgentSession session)
    {
        IAgentSession attached = await client.AttachSessionAsync(session.Id, new SessionAttachOptions { ReplayHistory = true }).ConfigureAwait(false);
        await using (attached.ConfigureAwait(false))
        {
            List<AgentEvent> replayed = [];
            using CancellationTokenSource replayCts = new(TimeSpan.FromSeconds(5));
            await foreach (AgentEvent evt in attached.WatchEventsAsync(afterSequence: 0, replayCts.Token).ConfigureAwait(false))
            {
                replayed.Add(evt);
                if (evt is TurnEvent { IsCompleted: true } && replayed.Count >= 2)
                {
                    break;
                }
            }

            await Assert.That(replayed.Count).IsGreaterThanOrEqualTo(2);
        }

        await session.SleepAsync().ConfigureAwait(false);
        IAgentSession forked = await session.ForkAsync(new SessionForkOptions { BranchName = "exp" }).ConfigureAwait(false);
        await using (forked.ConfigureAwait(false))
        {
            await Assert.That(forked.Id).IsNotEqualTo(session.Id);
            IReadOnlyList<SessionSummary> sessions = await client.ListSessionsAsync().ConfigureAwait(false);
            await Assert.That(sessions.Any(s => s.SessionId == session.Id)).IsTrue();
            await Assert.That(sessions.Any(s => s.SessionId == forked.Id)).IsTrue();
        }
    }

    private static async Task VerifySingleSlotYieldAndChildAsync(IAgentClient client, string tempRoot)
    {
        IAgentSession parent = await client.CreateSessionAsync(new AgentSessionOptions
        {
            WorkingDirectory = Path.Combine(tempRoot, "work", "parent"),
        }).ConfigureAwait(false);
        await using (parent.ConfigureAwait(false))
        {
            TurnResult p1 = await parent.SendAsync(PromptInput.FromText("start parent")).ConfigureAwait(false);
            await Assert.That(p1.Outcome).IsEqualTo(TurnOutcome.Success);
            await parent.SleepAsync().ConfigureAwait(false);

            IAgentSession child = await parent.ForkAsync(new SessionForkOptions { BranchName = "child" }).ConfigureAwait(false);
            await using (child.ConfigureAwait(false))
            {
                TurnResult childTurn = await child.SendAsync(PromptInput.FromText("run child")).ConfigureAwait(false);
                await Assert.That(childTurn.Outcome).IsEqualTo(TurnOutcome.Success);
            }

            TurnResult p2 = await parent.SendAsync(PromptInput.FromText("resume parent")).ConfigureAwait(false);
            await Assert.That(p2.Outcome).IsEqualTo(TurnOutcome.Success);
        }
    }

    private static async Task VerifyGracefulDrainAsync(
        ServiceProvider sp,
        WorkerId workerId,
        TaskCompletionSource workStarted,
        TaskCompletionSource allowFinish,
        Func<bool> isCompleted)
    {
        AgentWorkerService worker = sp.GetRequiredService<AgentWorkerService>();
        IWorkQueue queue = sp.GetRequiredService<IWorkQueue>();
        await queue.EnqueueAsync(new WorkItem
        {
            Id = "drain-item-1",
            IdempotencyKey = "drain-k1",
            RootRunId = new RunId("r-drain"),
            PayloadType = "slow",
            PayloadJson = "{}",
        }).ConfigureAwait(false);

        await workStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        Task stopTask = worker.StopAsync(CancellationToken.None);
        await Assert.That(worker.IsDraining).IsTrue();

        allowFinish.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(isCompleted()).IsTrue();

        NatsWorkerRegistry workerRegistry = sp.GetRequiredService<NatsWorkerRegistry>();
        await Assert.That(await workerRegistry.GetWorkerAsync(workerId).ConfigureAwait(false)).IsNull();
    }

    private static InMemoryHarnessDriver CreateEchoDriver(AgentProviderId provider) =>
        new(provider)
        {
            ConnectionOpened = (connection, stdin, _) =>
            {
                string currentTurnId = "turn-0";
                connection.SendPromptHandler = async (prompt, sendKey, ct) =>
                {
                    currentTurnId = $"turn-{sendKey}";
                    byte[] lineBytes = Encoding.UTF8.GetBytes(prompt.CombinedText);
                    await stdin.WriteLineAsync(lineBytes, ct).ConfigureAwait(false);
                };
                connection.LineHandler = (lineNo, lineBytes, readAtUtc, _) =>
                {
                    string text = Encoding.UTF8.GetString(lineBytes.Span);
                    TurnEvent evt = new()
                    {
                        SessionId = connection.Spec.SessionId,
                        Sequence = lineNo,
                        JournalEpoch = "j1",
                        WorkerEpoch = 1,
                        AgentEpoch = 1,
                        SourceTimestampUtc = readAtUtc,
                        PublishedAtUtc = readAtUtc,
                        EventId = $"evt-{connection.Spec.SessionId.Value}-{lineNo}",
                        TurnId = currentTurnId,
                        IsCompleted = true,
                        Outcome = TurnOutcome.Success,
                        StopReason = "end_turn",
                        StructuredOutputJson = text,
                    };
                    return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([evt]);
                };
            },
        };

    private static FakeProcessSessionScript CreateEchoProcessScript() => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
    };

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-nats-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
    {
        if (Directory.Exists(path))
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }
    }

    private sealed class DelegateWorkItemExecutor(Func<WorkLease, CancellationToken, Task<WorkResult>> handler) : IWorkItemExecutor
    {
        public Task<WorkResult> ExecuteAsync(WorkLease lease, CancellationToken ct = default) =>
            handler(lease, ct);
    }
}
