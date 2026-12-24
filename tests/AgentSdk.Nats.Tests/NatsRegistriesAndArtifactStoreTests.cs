using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.ObjectStore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsRegistriesAndArtifactStoreTests
{
    [Test]
    public async Task NatsSessionRegistry_Crud_Cas_Filter_And_Delete()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsSessionRegistry registry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            DateTimeOffset now = DateTimeOffset.UtcNow;
            SessionSnapshot snap1 = CreateSnapshot($"reg-1-{Guid.NewGuid():N}"[..12], AgentProviderId.Claude, "architect", "run-a", SessionState.WarmIdle, now);
            SessionSnapshot snap2 = CreateSnapshot($"reg-2-{Guid.NewGuid():N}"[..12], AgentProviderId.Grok, "reviewer", "run-b", SessionState.AsleepIdle, now.AddSeconds(5));

            await VerifySessionCasLifecycleAsync(registry, snap1).ConfigureAwait(false);

            await registry.SaveAsync(snap2).ConfigureAwait(false);
            IReadOnlyList<SessionSummary> all = await registry.ListAsync().ConfigureAwait(false);
            await Assert.That(all.Count).IsEqualTo(2);
            await Assert.That(all[0].SessionId).IsEqualTo(snap2.SessionId);

            IReadOnlyList<SessionSummary> filtered = await registry.ListAsync(new SessionFilter
            {
                Provider = AgentProviderId.Claude,
                State = SessionState.WarmIdle,
                AgentSlug = "architect",
            }).ConfigureAwait(false);
            await Assert.That(filtered.Count).IsEqualTo(1);
            await Assert.That(filtered[0].SessionId).IsEqualTo(snap1.SessionId);

            await Assert.That(await registry.DeleteAsync(snap1.SessionId).ConfigureAwait(false)).IsTrue();
            await Assert.That(await registry.DeleteAsync(snap1.SessionId).ConfigureAwait(false)).IsFalse();
            await Assert.That(await registry.GetAsync(snap1.SessionId).ConfigureAwait(false)).IsNull();
        }
    }

    [Test]
    public async Task NatsWorkerRegistry_Upsert_Filters_Expired_And_Lists_WorkerNodeInfos()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsWorkerRegistry registry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            DateTimeOffset now = DateTimeOffset.UtcNow;
            WorkerCapabilityAdvertisement live = new()
            {
                WorkerId = new WorkerId("w-live"),
                SupportedProviders = [AgentProviderId.Claude],
                PlacementTags = ["linux"],
                HostCapabilities = ["gpu"],
                MaxConcurrency = 4,
                ActiveSlots = 1,
                HeartbeatExpiresAtUtc = now.AddMinutes(2),
            };
            WorkerCapabilityAdvertisement expired = new()
            {
                WorkerId = new WorkerId("w-expired"),
                SupportedProviders = [AgentProviderId.Grok],
                HeartbeatExpiresAtUtc = now.AddSeconds(-5),
            };

            await registry.UpsertHeartbeatAsync(live, os: "linux", profile: "prod").ConfigureAwait(false);
            await registry.UpsertHeartbeatAsync(expired, os: "linux", profile: "prod").ConfigureAwait(false);

            await Assert.That(await registry.GetWorkerAsync(live.WorkerId).ConfigureAwait(false)).IsNotNull();
            await Assert.That(await registry.GetWorkerAsync(expired.WorkerId).ConfigureAwait(false)).IsNull();

            IReadOnlyList<WorkerNodeInfo> nodes = await registry.ListWorkerNodeInfosAsync().ConfigureAwait(false);
            await Assert.That(nodes.Count).IsEqualTo(1);
            await Assert.That(nodes[0].WorkerId).IsEqualTo(live.WorkerId);
            await Assert.That(nodes[0].MaxConcurrency).IsEqualTo(4);
            await Assert.That(nodes[0].ActiveSlots).IsEqualTo(1);

            await registry.RemoveWorkerAsync(live.WorkerId).ConfigureAwait(false);
            await Assert.That(await registry.GetWorkerAsync(live.WorkerId).ConfigureAwait(false)).IsNull();
        }
    }

    [Test]
    public async Task NatsCapabilityRegistry_Live_WatchAsync_HotReloads_Across_Two_Connections()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn1 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn1.ConfigureAwait(false))
        {
            NatsConnection conn2 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn2.ConfigureAwait(false))
            {
                await RunCapabilityHotReloadScenarioAsync(conn1, conn2).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task NatsArtifactStore_Verifies_Sha256_Rejects_Tampering_And_Stores_Archives()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsArtifactStore store = new(conn, provisioner, subjects, serializer);

            ArtifactMetadata meta = await store.WriteAsync("run-1", "report.md", "text/markdown", "# Trusted Report", createdBy: "worker-1").ConfigureAwait(false);
            ArtifactEntry? readBack = await store.ReadAsync("run-1", "report.md").ConfigureAwait(false);
            await Assert.That(readBack).IsNotNull();
            await Assert.That(readBack!.Content).IsEqualTo("# Trusted Report");
            await Assert.That(readBack.Metadata.Sha256).IsEqualTo(meta.Sha256);

            IReadOnlyList<ArtifactMetadata> list = await store.ListAsync("run-1").ConfigureAwait(false);
            await Assert.That(list.Count).IsEqualTo(1);
            await Assert.That(list[0].Name).IsEqualTo("report.md");

            INatsObjStore objStore = await provisioner.GetObjectStoreAsync(subjects.ArtifactsBucket).ConfigureAwait(false);
            await VerifyArtifactTamperRejectedAsync(store, objStore, serializer).ConfigureAwait(false);
            await VerifyArchiveRoundTripAndTamperAsync(store, objStore).ConfigureAwait(false);
        }
    }

    private static async Task VerifySessionCasLifecycleAsync(NatsSessionRegistry registry, SessionSnapshot snap1)
    {
        (bool created, ulong rev1) = await registry.TrySaveCompareAndSwapAsync(snap1, expectedRevision: 0).ConfigureAwait(false);
        await Assert.That(created).IsTrue();
        await Assert.That(rev1).IsGreaterThan(0UL);

        (bool dupCreated, _) = await registry.TrySaveCompareAndSwapAsync(snap1, expectedRevision: 0).ConfigureAwait(false);
        await Assert.That(dupCreated).IsFalse();

        (bool staleUpdated, _) = await registry.TrySaveCompareAndSwapAsync(snap1 with { CompletedTurns = 1 }, expectedRevision: rev1 + 10).ConfigureAwait(false);
        await Assert.That(staleUpdated).IsFalse();

        (bool updated, ulong rev2) = await registry.TrySaveCompareAndSwapAsync(snap1 with { CompletedTurns = 2 }, expectedRevision: rev1).ConfigureAwait(false);
        await Assert.That(updated).IsTrue();
        await Assert.That(rev2).IsGreaterThan(rev1);

        (SessionSnapshot? fetched, ulong fetchedRev) = await registry.GetEntryAsync(snap1.SessionId).ConfigureAwait(false);
        await Assert.That(fetched).IsNotNull();
        await Assert.That(fetched!.CompletedTurns).IsEqualTo(2);
        await Assert.That(fetchedRev).IsEqualTo(rev2);
    }

    private static async Task RunCapabilityHotReloadScenarioAsync(NatsConnection conn1, NatsConnection conn2)
    {
        (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner1) = NatsBrokerFixture.CreateIsolatedFabric(conn1);
        await provisioner1.ProvisionAsync().ConfigureAwait(false);
        NatsFabricProvisioner provisioner2 = new(conn2, options, subjects);

        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        NatsCapabilityRegistry writer = new(conn1, provisioner1, subjects, serializer);
        await using (writer.ConfigureAwait(false))
        {
            NatsCapabilityRegistry watcher = new(conn2, provisioner2, subjects, serializer);
            await using (watcher.ConfigureAwait(false))
            {
                CapabilityWatchTracker tracker = new(watcher);
                await watcher.StartWatchingAsync().ConfigureAwait(false);
                await PublishSampleCapabilitiesAsync(writer).ConfigureAwait(false);

                await tracker.WaitForInitialAsync().ConfigureAwait(false);
                await Assert.That(watcher.GetAgent("hot-agent")?.DisplayName).IsEqualTo("Hot Agent");
                await Assert.That(watcher.GetSkill("hot-skill")?.Version).IsEqualTo("1.0.0");
                await Assert.That(watcher.GetMcpServer("hot-mcp")?.Name).IsEqualTo("hot-mcp");

                await writer.DeleteAgentAsync("hot-agent").ConfigureAwait(false);
                await tracker.WaitForDeleteAsync().ConfigureAwait(false);
                await Assert.That(watcher.GetAgent("hot-agent")).IsNull();
            }
        }
    }

    private static async Task PublishSampleCapabilitiesAsync(NatsCapabilityRegistry writer)
    {
        await writer.PublishAgentAsync(new AgentPackage
        {
            Slug = "hot-agent",
            Version = "1.0.0",
            DisplayName = "Hot Agent",
            Description = "Live-reloaded agent",
            SystemPrompt = "Be helpful.",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
        }).ConfigureAwait(false);

        await writer.PublishSkillAsync(new SkillPackage
        {
            Name = "hot-skill",
            Version = "1.0.0",
            Description = "Live-reloaded skill",
            BodyMarkdown = "# Skill\nHello",
        }).ConfigureAwait(false);

        await writer.PublishMcpServerAsync(new StreamableHttpMcpServer
        {
            Name = "hot-mcp",
            Endpoint = new Uri("https://example.invalid/mcp"),
        }).ConfigureAwait(false);
    }

    private static async Task VerifyArtifactTamperRejectedAsync(
        NatsArtifactStore store,
        INatsObjStore objStore,
        IAgentSerializer serializer)
    {
        const string key = "art.run-1.report_md";
        byte[] raw = await objStore.GetBytesAsync(key).ConfigureAwait(false);
        NatsArtifactEnvelope original = serializer.Deserialize<NatsArtifactEnvelope>(raw);
        NatsArtifactEnvelope tampered = original with { Content = "# TAMPERED REPORT" };
        await objStore.PutAsync(key, serializer.Serialize(tampered).ToArray()).ConfigureAwait(false);

        await Assert.That(async () => await store.ReadAsync("run-1", "report.md").ConfigureAwait(false))
            .Throws<AgentProtocolException>();
    }

    private static async Task VerifyArchiveRoundTripAndTamperAsync(NatsArtifactStore store, INatsObjStore objStore)
    {
        byte[] archiveBytes = Encoding.UTF8.GetBytes("binary-bundle-contents");
        string sha = await store.PutArchiveAsync(archiveBytes, description: "skill bundle").ConfigureAwait(false);
        byte[]? fetchedArchive = await store.GetArchiveAsync(sha).ConfigureAwait(false);
        await Assert.That(fetchedArchive).IsNotNull();
        await Assert.That(fetchedArchive!).IsEquivalentTo(archiveBytes);

        await objStore.PutAsync($"archive.{sha}", Encoding.UTF8.GetBytes("corrupted")).ConfigureAwait(false);
        await Assert.That(async () => await store.GetArchiveAsync(sha).ConfigureAwait(false))
            .Throws<AgentProtocolException>();
    }

    private static SessionSnapshot CreateSnapshot(
        string id,
        AgentProviderId provider,
        string agentSlug,
        string runId,
        SessionState state,
        DateTimeOffset updatedAtUtc) => new()
        {
            SessionId = new SessionId(id),
            Provider = provider,
            AgentSlug = agentSlug,
            RunId = new RunId(runId),
            State = state,
            UpdatedAtUtc = updatedAtUtc,
        };

    private sealed class CapabilityWatchTracker
    {
        private readonly TaskCompletionSource _agentAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _skillAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _mcpAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _agentDeleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CapabilityWatchTracker(NatsCapabilityRegistry watcher)
        {
            watcher.CapabilityChanged += OnChanged;
        }

        public Task WaitForInitialAsync() =>
            Task.WhenAll(_agentAdded.Task, _skillAdded.Task, _mcpAdded.Task).WaitAsync(TimeSpan.FromSeconds(10));

        public Task WaitForDeleteAsync() =>
            _agentDeleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        private void OnChanged(string kind, string key)
        {
            if (string.Equals(kind, "agent", StringComparison.Ordinal) && string.Equals(key, "hot-agent", StringComparison.Ordinal))
            {
                if (!_agentAdded.Task.IsCompleted)
                {
                    _agentAdded.TrySetResult();
                }
                else
                {
                    _agentDeleted.TrySetResult();
                }
            }
            else if (string.Equals(kind, "skill", StringComparison.Ordinal) && string.Equals(key, "hot-skill", StringComparison.Ordinal))
            {
                _skillAdded.TrySetResult();
            }
            else if (string.Equals(kind, "mcp", StringComparison.Ordinal) && string.Equals(key, "hot-mcp", StringComparison.Ordinal))
            {
                _mcpAdded.TrySetResult();
            }
        }
    }
}
