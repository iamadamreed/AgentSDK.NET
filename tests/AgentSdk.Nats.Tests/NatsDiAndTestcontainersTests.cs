using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Session.Storage;
using AgentSdk.Worker;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using Testcontainers.Nats;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsDiAndTestcontainersTests
{
    [Test]
    public async Task AddAgentNats_Registers_All_Core_Services_And_Replaces_IAgentClient()
    {
        ServiceCollection services = new();
        services.AddAgentNats(opts =>
        {
            opts.Url = "nats://127.0.0.1:4222";
            opts.SubjectPrefix = "di-test";
            opts.Storage = StreamStorage.Memory;
            opts.UseNatsAgentClient = true;
        });

        ServiceProvider provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            await Assert.That(provider.GetRequiredService<SubjectRegistry>().SubjectPrefix).IsEqualTo("di-test");
            await Assert.That(provider.GetRequiredService<IAgentSerializer>()).IsNotNull();
            await Assert.That(provider.GetRequiredService<NatsFabricProvisioner>()).IsNotNull();
            await Assert.That(provider.GetRequiredService<ISessionJournal>()).IsTypeOf<NatsSessionJournal>();
            await Assert.That(provider.GetRequiredService<ISessionRegistry>()).IsTypeOf<NatsSessionRegistry>();
            await Assert.That(provider.GetRequiredService<IWorkQueue>()).IsNotNull();
            await Assert.That(provider.GetRequiredService<IAgentClient>()).IsTypeOf<NatsAgentClient>();
        }
    }

    [Test]
    public async Task Testcontainers_Nats_Container_Provisions_And_Appends_Journal()
    {
        if (!NatsBrokerFixture.IsDockerAvailable())
        {
            Skip.Test("Docker daemon is not available on this host.");
            return;
        }

        NatsContainer container = new NatsBuilder("nats:2.11-alpine")
            .WithCommand("-js")
            .Build();
        await using (container.ConfigureAwait(false))
        {
            await container.StartAsync().ConfigureAwait(false);

            NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(container.GetConnectionString()).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false))
            {
                (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
                await provisioner.ProvisionAsync().ConfigureAwait(false);

                IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
                NatsSessionJournal journal = new(conn, provisioner, subjects, serializer);
                SessionId sid = new($"tc-{Guid.NewGuid():N}"[..12]);

                AgentEvent appended = await journal.AppendAsync(new TurnEvent
                {
                    SessionId = sid,
                    Sequence = 0,
                    JournalEpoch = "j1",
                    SourceTimestampUtc = DateTimeOffset.UtcNow,
                    PublishedAtUtc = DateTimeOffset.UtcNow,
                    EventId = "tc-evt-1",
                    TurnId = "turn-1",
                    IsCompleted = true,
                    Outcome = TurnOutcome.Success,
                    StopReason = "end_turn",
                }, expectedLastSequence: 0).ConfigureAwait(false);

                await Assert.That(appended.Sequence).IsEqualTo(1UL);
                await Assert.That(await journal.GetLastSequenceAsync(sid).ConfigureAwait(false)).IsEqualTo(1UL);
            }
        }
    }

    [Test]
    public async Task AddAgentWorker_Preserves_Custom_ImplementationType_When_Decorated_With_Sandbox()
    {
        ProcessHostCreationCounter counter = new();
        ServiceCollection services = new();
        services.AddSingleton(counter);
        services.AddSingleton<IProcessHost, FakeProcessHost>();
        services.AddAgentNats(opts =>
        {
            opts.Url = "nats://127.0.0.1:4222";
            opts.SubjectPrefix = "di-worker-impl";
            opts.Storage = StreamStorage.Memory;
        });
        services.AddAgentWorker(opts =>
        {
            opts.WorkerId = new WorkerId("w-impl");
            opts.SandboxPolicy = new SandboxPolicy();
        });

        ServiceProvider provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            IProcessHost resolved = provider.GetRequiredService<IProcessHost>();
            await Assert.That(resolved).IsTypeOf<SandboxedProcessHost>();
            await Assert.That(counter.Count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task AddAgentWorker_DoubleRegistration_Is_Idempotent()
    {
        ProcessHostCreationCounter counter = new();
        ServiceCollection services = new();
        services.AddSingleton(counter);
        services.AddSingleton<IProcessHost, FakeProcessHost>();
        services.AddAgentNats(opts =>
        {
            opts.Url = "nats://127.0.0.1:4222";
            opts.SubjectPrefix = "di-worker-idemp";
            opts.Storage = StreamStorage.Memory;
        });
        services.AddAgentWorker(opts =>
        {
            opts.WorkerId = new WorkerId("w-idemp");
            opts.SandboxPolicy = new SandboxPolicy();
        });
        services.AddAgentWorker(opts =>
        {
            opts.WorkerId = new WorkerId("w-idemp");
            opts.SandboxPolicy = new SandboxPolicy();
        });

        ServiceProvider provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            List<IHostedService> hostedServices = [.. provider.GetServices<IHostedService>()];
            await Assert.That(hostedServices.Count(static s => s is AgentWorkerService)).IsEqualTo(1);

            IProcessHost resolved = provider.GetRequiredService<IProcessHost>();
            await Assert.That(resolved).IsTypeOf<SandboxedProcessHost>();
            await Assert.That(counter.Count).IsEqualTo(1);
        }
    }

    private sealed class ProcessHostCreationCounter
    {
        public int Count { get; set; }
    }

    private sealed class FakeProcessHost : IProcessHost
    {
        public FakeProcessHost(ProcessHostCreationCounter counter)
        {
            counter.Count++;
        }

        public Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
