using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Mcp;
using AgentSdk.Nats.Collaboration;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M11CollaborationAndBarriersTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 11, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NatsCollaborationBusHandler_Coalesces_P0_Wake_Drains_And_Acks_Only_After_SendAdmittedEvent()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider time = new(BaseTime);
            using InMemoryWorkQueue wakeQueue = new(timeProvider: time);
            RunId runId = new("run-m11-collab");

            using NatsCollaborationBusHandler handler = new(
                conn,
                provisioner,
                subjects,
                wakeQueue,
                serializer,
                defaultRunId: runId,
                timeProvider: time);

            await VerifyInboxCoalesceRedeliverAndConfirmAsync(handler, wakeQueue).ConfigureAwait(false);
        }
    }

    private static async Task VerifyInboxCoalesceRedeliverAndConfirmAsync(
        NatsCollaborationBusHandler handler,
        InMemoryWorkQueue wakeQueue)
    {
        SessionId sender = new("sess-sender");
        SessionId recipient = new("sess-recipient");

        CollaborationMessageResult msg1 = await handler
            .SendMessageAsync(sender, recipient.Value, "first-normal", urgent: false)
            .ConfigureAwait(false);
        CollaborationMessageResult msg2 = await handler
            .SendMessageAsync(sender, recipient.Value, "second-urgent", urgent: true)
            .ConfigureAwait(false);

        await VerifyCoalescedWakeItemAsync(wakeQueue, recipient, expectedSeq: 0UL).ConfigureAwait(false);

        IReadOnlyList<InboxMessageItem> batch = await handler.ReadInboxAsync(recipient).ConfigureAwait(false);
        await Assert.That(batch.Count).IsEqualTo(2);
        await Assert.That(batch[0].Id).IsEqualTo(msg2.MessageId);
        await Assert.That(batch[1].Id).IsEqualTo(msg1.MessageId);
        await Assert.That(await handler.GetLastAckedSequenceAsync(recipient).ConfigureAwait(false)).IsEqualTo(0UL);

        int nacked = await handler.ReleaseUnadmittedInboxAsync(recipient, [msg1.MessageId, msg2.MessageId]).ConfigureAwait(false);
        await Assert.That(nacked).IsEqualTo(2);
        await Assert.That(await handler.GetLastAckedSequenceAsync(recipient).ConfigureAwait(false)).IsEqualTo(0UL);

        IReadOnlyList<InboxMessageItem> redelivered = await handler.ReadInboxAsync(recipient).ConfigureAwait(false);
        await Assert.That(redelivered.Count).IsEqualTo(2);

        SendAdmittedEvent admitted = new()
        {
            Sequence = 1,
            EventId = "evt-admit-1",
            JournalEpoch = "j1",
            SessionId = recipient,
            SendKey = "admit-batch-1",
            Verb = "inbox_delivery",
        };
        int acked = await handler.ConfirmInboxAdmittedAsync(recipient, [msg1.MessageId, msg2.MessageId], admitted).ConfigureAwait(false);
        await Assert.That(acked).IsEqualTo(2);
        await Assert.That(await handler.GetLastAckedSequenceAsync(recipient).ConfigureAwait(false)).IsEqualTo(2UL);

        await handler.SendMessageAsync(sender, recipient.Value, "after-ack", urgent: false).ConfigureAwait(false);
        await VerifyCoalescedWakeItemAsync(wakeQueue, recipient, expectedSeq: 2UL).ConfigureAwait(false);
    }

    [Test]
    public async Task NatsCollaborationBusHandler_BroadcastStatusAsync_Publishes_Volatile_Status_Payload()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider time = new(BaseTime);
            using InMemoryWorkQueue wakeQueue = new(timeProvider: time);
            RunId runId = new("run-m11-status");
            SessionId sessionId = new("sess-worker");

            using NatsCollaborationBusHandler handler = new(
                conn,
                provisioner,
                subjects,
                wakeQueue,
                serializer,
                defaultRunId: runId,
                timeProvider: time);

            string subject = subjects.AgentStatusSubject(runId, sessionId);
            INatsSub<byte[]> sub = await conn
                .SubscribeCoreAsync<byte[]>(subject, serializer: NatsRawSerializer<byte[]>.Default)
                .ConfigureAwait(false);
            await using (sub.ConfigureAwait(false))
            {
                await conn.PingAsync().ConfigureAwait(false);
                BroadcastStatusResult res = await handler
                    .BroadcastStatusAsync(sessionId, "running", "Halfway done", progressPct: 50)
                    .ConfigureAwait(false);
                await Assert.That(res.Status).IsEqualTo("running");
                await Assert.That(res.PublishedAtUtc).IsEqualTo(BaseTime);

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
                NatsMsg<byte[]> received = await sub.Msgs.ReadAsync(cts.Token).ConfigureAwait(false);
                NatsStatusBroadcast decoded = serializer.Deserialize<NatsStatusBroadcast>(received.Data!);
                await Assert.That(decoded.SessionId).IsEqualTo(sessionId.Value);
                await Assert.That(decoded.RunId).IsEqualTo(runId.Value);
                await Assert.That(decoded.Status).IsEqualTo("running");
                await Assert.That(decoded.Summary).IsEqualTo("Halfway done");
                await Assert.That(decoded.ProgressPct).IsEqualTo(50);
            }
        }
    }

    [Test]
    public async Task NatsParallelBarrierStore_Handles_Concurrent_Cas_All_And_Unreachable_Quorum()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsParallelBarrierStore store = new(provisioner, subjects, serializer, new FakeTimeProvider(BaseTime));

            string allGroup = $"grp-all-{Guid.NewGuid():N}";
            string[] children = ["c1", "c2", "c3", "c4"];
            _ = await store.CreateBarrierAsync(allGroup, new SessionId("p1"), new RunId("r1"), children, "all").ConfigureAwait(false);

            Task<(bool ShouldEmitWake, string? WakeMessageId, NatsBarrierState State)>[] racers =
                [.. children.Select(c => store.RecordChildCompletionAsync(allGroup, c, succeeded: true))];
            (bool ShouldEmitWake, string? WakeMessageId, NatsBarrierState State)[] outcomes = await Task.WhenAll(racers).ConfigureAwait(false);

            List<(bool ShouldEmitWake, string? WakeMessageId, NatsBarrierState State)> winners =
                [.. outcomes.Where(static o => o.ShouldEmitWake)];
            await Assert.That(winners.Count).IsEqualTo(1);
            await Assert.That(winners[0].WakeMessageId).IsEqualTo($"barrier-wake-{allGroup}");

            string quorumGroup = $"grp-q-{Guid.NewGuid():N}";
            _ = await store.CreateBarrierAsync(quorumGroup, new SessionId("p1"), new RunId("r1"), ["q1", "q2", "q3"], "quorum", quorum: 2)
                .ConfigureAwait(false);

            (bool w1, _, _) = await store.RecordChildCompletionAsync(quorumGroup, "q1", succeeded: false).ConfigureAwait(false);
            (bool w2, string? wakeId2, NatsBarrierState s2) = await store.RecordChildCompletionAsync(quorumGroup, "q2", succeeded: false).ConfigureAwait(false);
            (bool w3, _, NatsBarrierState s3) = await store.RecordChildCompletionAsync(quorumGroup, "q3", succeeded: true).ConfigureAwait(false);

            await Assert.That(w1).IsFalse();
            await Assert.That(w2).IsTrue();
            await Assert.That(wakeId2).IsEqualTo($"barrier-wake-{quorumGroup}");
            await Assert.That(s2.IsEarlyUnreachableWake).IsTrue();
            await Assert.That(w3).IsFalse();
            await Assert.That(s3.SucceededChildIds.Count).IsEqualTo(1);
            await Assert.That(s3.FailedChildIds.Count).IsEqualTo(2);
        }
    }

    [Test]
    public async Task NatsSubagentBusHandler_Creates_Barrier_PreEnqueue_And_Emits_Single_Wake_Before_Ack()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider time = new(BaseTime);
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer, time);
            NatsWorkQueue workQueue = new(conn, provisioner, subjects, workerRegistry, serializer, time, options: options);
            await using (workQueue.ConfigureAwait(false))
            {
                NatsParallelBarrierStore barrierStore = new(provisioner, subjects, serializer, time);
                NatsSubagentBusHandler handler = new(
                    workQueue,
                    barrierStore,
                    provisioner,
                    subjects,
                    serializer,
                    defaultRunId: new RunId("run-m11-sub"),
                    timeProvider: time,
                    profile: options.Profile);

                SessionId parent = new("sess-parent");
                ParallelSpawnResult spawned = await handler.SpawnParallelAsync(
                    parent,
                    [
                        new ParallelTaskSpec("worker-a", "Do A", ["SPEC.md"], Fork: false),
                        new ParallelTaskSpec("worker-b", "Do B", ["PLAN.md"], Fork: true),
                    ],
                    joinPolicy: "all",
                    quorum: null).ConfigureAwait(false);

                NatsBarrierState? barrier = await barrierStore.GetBarrierAsync(spawned.GroupId).ConfigureAwait(false);
                await Assert.That(barrier).IsNotNull();
                await Assert.That(barrier!.TotalCount).IsEqualTo(2);

                await VerifyChildrenAndWakeOrderAsync(workerRegistry, workQueue, handler, time, spawned)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task VerifyChildrenAndWakeOrderAsync(
        NatsWorkerRegistry workerRegistry,
        NatsWorkQueue workQueue,
        NatsSubagentBusHandler handler,
        FakeTimeProvider time,
        ParallelSpawnResult spawned)
    {
        WorkerCapabilityAdvertisement worker = new()
        {
            WorkerId = new WorkerId("w-m11"),
            MaxConcurrency = 8,
            HeartbeatExpiresAtUtc = time.GetUtcNow().AddMinutes(5),
        };
        await workerRegistry.UpsertHeartbeatAsync(worker).ConfigureAwait(false);

        WorkLease lease1 = (await workQueue.TryDequeueAsync(worker).ConfigureAwait(false))!;
        WorkLease lease2 = (await workQueue.TryDequeueAsync(worker).ConfigureAwait(false))!;

        string combined = string.Concat(lease1.Item.PayloadJson, "|", lease2.Item.PayloadJson);
        await Assert.That(combined).Contains("SPEC.md");
        await Assert.That(combined).Contains("PLAN.md");
        await Assert.That(combined).Contains("Do A");
        await Assert.That(combined).Contains("Do B");
        await Assert.That(lease1.Item.CacheWarmUntilUtc).IsNotNull();

        bool w1 = await handler.CompleteChildAsync(
            lease1.LeaseId,
            spawned.GroupId,
            lease1.Item.Id,
            new WorkResult(lease1.Item.Id, lease1.Item.IdempotencyKey, Succeeded: true)).ConfigureAwait(false);
        await Assert.That(w1).IsFalse();

        bool w2 = await handler.CompleteChildAsync(
            lease2.LeaseId,
            spawned.GroupId,
            lease2.Item.Id,
            new WorkResult(lease2.Item.Id, lease2.Item.IdempotencyKey, Succeeded: true)).ConfigureAwait(false);
        await Assert.That(w2).IsTrue();

        WorkLease? wakeLease = await workQueue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(wakeLease).IsNotNull();
        await Assert.That(wakeLease!.Item.Lane).IsEqualTo(WorkPriorityLane.P0Interactive);
        await Assert.That(wakeLease.Item.PayloadType).IsEqualTo("barrier_wake");
        await Assert.That(wakeLease.Item.Id).IsEqualTo($"barrier-wake-{spawned.GroupId}");

        using JsonDocument doc = JsonDocument.Parse(wakeLease.Item.PayloadJson);
        await Assert.That(doc.RootElement.GetProperty("groupId"u8).GetString()).IsEqualTo(spawned.GroupId);
        await Assert.That(doc.RootElement.GetProperty("isEarlyUnreachableWake"u8).GetBoolean()).IsFalse();

        _ = await workQueue.AckAsync(
            wakeLease.LeaseId,
            new WorkResult(wakeLease.Item.Id, wakeLease.Item.IdempotencyKey, Succeeded: true)).ConfigureAwait(false);
    }

    private static async Task VerifyCoalescedWakeItemAsync(
        InMemoryWorkQueue wakeQueue,
        SessionId recipient,
        ulong expectedSeq)
    {
        WorkerCapabilityAdvertisement worker = new()
        {
            WorkerId = new WorkerId("w-wake"),
            MaxConcurrency = 4,
            HeartbeatExpiresAtUtc = BaseTime.AddMinutes(5),
        };
        await wakeQueue.RegisterWorkerAsync(worker).ConfigureAwait(false);

        WorkLease? wakeLease = await wakeQueue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(wakeLease).IsNotNull();
        await Assert.That(wakeLease!.Item.Lane).IsEqualTo(WorkPriorityLane.P0Interactive);
        await Assert.That(wakeLease.Item.IdempotencyKey).IsEqualTo(
            NatsCollaborationBusHandler.BuildWakeIdempotencyKey(recipient, expectedSeq));

        WorkLease? duplicate = await wakeQueue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(duplicate).IsNull();

        _ = await wakeQueue.AckAsync(
            wakeLease.LeaseId,
            new WorkResult(wakeLease.Item.Id, wakeLease.Item.IdempotencyKey, Succeeded: true)).ConfigureAwait(false);
    }
}
