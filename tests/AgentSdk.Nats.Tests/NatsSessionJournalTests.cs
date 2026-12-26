using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsSessionJournalTests
{
    [Test]
    public async Task Append_Assigns_Contiguous_Sequences_And_Reads_Ranges()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsSessionJournal journal = new(conn, provisioner, subjects, serializer);

            SessionId sid = new($"journal-{Guid.NewGuid():N}"[..14]);
            await Assert.That(await journal.GetLastSequenceAsync(sid).ConfigureAwait(false)).IsEqualTo(0UL);

            AgentEvent e1 = await journal.AppendAsync(CreateTurnEvent(sid, "evt-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            AgentEvent e2 = await journal.AppendAsync(CreateTurnEvent(sid, "evt-2", completed: true), expectedLastSequence: 1).ConfigureAwait(false);
            AgentEvent e3 = await journal.AppendAsync(CreateTurnEvent(sid, "evt-3", completed: false), expectedLastSequence: 2).ConfigureAwait(false);

            await Assert.That(e1.Sequence).IsEqualTo(1UL);
            await Assert.That(e2.Sequence).IsEqualTo(2UL);
            await Assert.That(e3.Sequence).IsEqualTo(3UL);
            await Assert.That(await journal.GetLastSequenceAsync(sid).ConfigureAwait(false)).IsEqualTo(3UL);

            IReadOnlyList<AgentEvent> all = await journal.ReadRangeAsync(sid, afterSequence: 0, maxCount: 10).ConfigureAwait(false);
            await Assert.That(all.Select(static e => e.Sequence).ToArray()).IsEquivalentTo([1UL, 2UL, 3UL]);

            IReadOnlyList<AgentEvent> tail = await journal.ReadRangeAsync(sid, afterSequence: 1, maxCount: 1).ConfigureAwait(false);
            await Assert.That(tail.Count).IsEqualTo(1);
            await Assert.That(tail[0].EventId).IsEqualTo("evt-2");
        }
    }

    [Test]
    public async Task LostAck_Retry_With_Same_EventId_Is_Idempotent_While_Different_EventId_Throws_Conflict()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsSessionJournal journal = new(conn, provisioner, subjects, serializer);

            SessionId sid = new($"cas-{Guid.NewGuid():N}"[..12]);

            AgentEvent first = await journal.AppendAsync(CreateTurnEvent(sid, "m1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            await Assert.That(first.Sequence).IsEqualTo(1UL);

            AgentEvent recovered = await journal.AppendAsync(CreateTurnEvent(sid, "m1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            await Assert.That(recovered.Sequence).IsEqualTo(1UL);
            await Assert.That(await journal.GetLastSequenceAsync(sid).ConfigureAwait(false)).IsEqualTo(1UL);

            await Assert.That(async () => await journal.AppendAsync(CreateTurnEvent(sid, "m2", completed: false), expectedLastSequence: 0).ConfigureAwait(false))
                .Throws<SessionConflictException>();
        }
    }

    [Test]
    public async Task WatchAsync_Replays_From_Cursor_Across_New_Connection()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn1 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn1.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner1) = NatsBrokerFixture.CreateIsolatedFabric(conn1);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsSessionJournal journal1 = new(conn1, provisioner1, subjects, serializer);

            SessionId sid = new($"watch-{Guid.NewGuid():N}"[..14]);
            await journal1.AppendAsync(CreateTurnEvent(sid, "w1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            await journal1.AppendAsync(CreateTurnEvent(sid, "w2", completed: true), expectedLastSequence: 1).ConfigureAwait(false);

            NatsConnection conn2 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn2.ConfigureAwait(false))
            {
                NatsFabricProvisioner provisioner2 = new(conn2, options, subjects);
                NatsSessionJournal journal2 = new(conn2, provisioner2, subjects, serializer);

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
                List<AgentEvent> observed = [];
                Task watchTask = Task.Run(async () =>
                {
                    await foreach (AgentEvent evt in journal2.WatchAsync(sid, afterSequence: 1, cts.Token).ConfigureAwait(false))
                    {
                        observed.Add(evt);
                        if (observed.Count == 2)
                        {
                            break;
                        }
                    }
                }, cts.Token);

                await journal1.AppendAsync(CreateTurnEvent(sid, "w3", completed: false), expectedLastSequence: 2, cts.Token).ConfigureAwait(false);
                await watchTask.ConfigureAwait(false);

                await Assert.That(observed.Select(static e => e.EventId).ToArray()).IsEquivalentTo(["w2", "w3"]);
                await Assert.That(observed.Select(static e => e.Sequence).ToArray()).IsEquivalentTo([2UL, 3UL]);
            }
        }
    }

    [Test]
    public async Task AppendChecked_Falls_Back_To_Server_Head_When_CursorHint_Is_Stale()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn1 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn1.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner1) = NatsBrokerFixture.CreateIsolatedFabric(conn1);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsSessionJournal journal1 = new(conn1, provisioner1, subjects, serializer);

            SessionId sid = new($"stale-{Guid.NewGuid():N}"[..14]);
            AgentEvent e1 = await journal1.AppendAsync(CreateTurnEvent(sid, "s1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            await Assert.That(e1.Sequence).IsEqualTo(1UL);

            // Second writer advances the head behind journal1's back so journal1's cached cursor hint (1 -> s1) is stale.
            NatsConnection conn2 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn2.ConfigureAwait(false))
            {
                NatsFabricProvisioner provisioner2 = new(conn2, options, subjects);
                NatsSessionJournal journal2 = new(conn2, provisioner2, subjects, serializer);

                AgentEvent e2 = await journal2.AppendAsync(CreateTurnEvent(sid, "s2", completed: false), expectedLastSequence: 1).ConfigureAwait(false);
                await Assert.That(e2.Sequence).IsEqualTo(2UL);
            }

            // Speculative 1-RTT append with stale expectedLastSequence=1 must fall back to GetLastSubjectEntryAsync and throw SessionConflictException.
            await Assert.That(async () => await journal1.AppendAsync(CreateTurnEvent(sid, "s3", completed: false), expectedLastSequence: 1).ConfigureAwait(false))
                .Throws<SessionConflictException>();

            // Same eventId retry at expectedLastSequence=2 succeeds cleanly after refreshing hint.
            AgentEvent e3 = await journal1.AppendAsync(CreateTurnEvent(sid, "s3", completed: false), expectedLastSequence: 2).ConfigureAwait(false);
            await Assert.That(e3.Sequence).IsEqualTo(3UL);
        }
    }

    private static TurnEvent CreateTurnEvent(SessionId sessionId, string eventId, bool completed) => new()
    {
        SessionId = sessionId,
        Sequence = 0,
        JournalEpoch = "j1",
        WorkerEpoch = 1,
        AgentEpoch = 1,
        SourceTimestampUtc = DateTimeOffset.UtcNow,
        PublishedAtUtc = DateTimeOffset.UtcNow,
        EventId = eventId,
        TurnId = "turn-1",
        IsCompleted = completed,
        Outcome = completed ? TurnOutcome.Success : TurnOutcome.Unspecified,
        StopReason = completed ? "end_turn" : null,
    };
}
