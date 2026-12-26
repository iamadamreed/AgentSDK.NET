using System.Diagnostics;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsKvScanHelperTests
{
    [Test]
    public async Task ListActiveWorkers_Handles_Empty_Bucket_Purged_Keys_Tombstones_And_Live_Keys()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsWorkerRegistry registry = new(conn, provisioner, subjects, serializer);
            INatsKVStore store = await provisioner.GetKvStoreAsync(subjects.WorkersBucket).ConfigureAwait(false);

            // 1. Completely empty bucket
            Stopwatch sw = Stopwatch.StartNew();
            IReadOnlyList<NatsWorkerHeartbeatRecord> empty = await registry.ListActiveWorkersAsync().ConfigureAwait(false);
            TimeSpan emptyElapsed = sw.Elapsed;
            await Assert.That(empty.Count).IsEqualTo(0);

            // 2. Bucket with only a deleted tombstone
            WorkerCapabilityAdvertisement adv = new()
            {
                WorkerId = new WorkerId("w-del"),
                SupportedProviders = [AgentProviderId.Claude],
                HeartbeatExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
            };
            await registry.UpsertHeartbeatAsync(adv).ConfigureAwait(false);
            await registry.RemoveWorkerAsync(adv.WorkerId).ConfigureAwait(false);

            sw.Restart();
            IReadOnlyList<NatsWorkerHeartbeatRecord> afterDelete = await registry.ListActiveWorkersAsync().ConfigureAwait(false);
            TimeSpan deleteElapsed = sw.Elapsed;
            await Assert.That(afterDelete.Count).IsEqualTo(0);

            // 3. Bucket with only a purged key
            WorkerCapabilityAdvertisement purgedAdv = adv with { WorkerId = new WorkerId("w-purge") };
            await registry.UpsertHeartbeatAsync(purgedAdv).ConfigureAwait(false);
            await store.PurgeAsync("w-purge").ConfigureAwait(false);

            sw.Restart();
            IReadOnlyList<NatsWorkerHeartbeatRecord> afterPurge = await registry.ListActiveWorkersAsync().ConfigureAwait(false);
            TimeSpan purgeElapsed = sw.Elapsed;
            await Assert.That(afterPurge.Count).IsEqualTo(0);

            // 4. Live key mixed with deleted/purged keys
            WorkerCapabilityAdvertisement liveAdv = adv with { WorkerId = new WorkerId("w-live") };
            await registry.UpsertHeartbeatAsync(liveAdv).ConfigureAwait(false);

            sw.Restart();
            IReadOnlyList<NatsWorkerHeartbeatRecord> live = await registry.ListActiveWorkersAsync().ConfigureAwait(false);
            TimeSpan liveElapsed = sw.Elapsed;
            await Assert.That(live.Count).IsEqualTo(1);
            await Assert.That(live[0].Advertisement.WorkerId).IsEqualTo(liveAdv.WorkerId);

            Console.WriteLine($"NatsKvScanHelper timings: empty={emptyElapsed.TotalMilliseconds:F0}ms delete={deleteElapsed.TotalMilliseconds:F0}ms purge={purgeElapsed.TotalMilliseconds:F0}ms live={liveElapsed.TotalMilliseconds:F0}ms");
            await Assert.That(emptyElapsed).IsLessThan(TimeSpan.FromSeconds(3));
            await Assert.That(deleteElapsed).IsLessThan(TimeSpan.FromSeconds(3));
            await Assert.That(purgeElapsed).IsLessThan(TimeSpan.FromSeconds(3));
            await Assert.That(liveElapsed).IsLessThan(TimeSpan.FromSeconds(3));
        }
    }
}
