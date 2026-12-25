using System.Text;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Scheduling;
using AgentSdk.Nats.Serialization;
using AgentSdk.StageGates;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M12SchedulesAndUndoWindowTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NatsScheduleStore_HeaderFormatters_Produce_Valid_Rfc3339_And_Clamped_Ttl()
    {
        string atHeader = NatsScheduleStore.FormatAtScheduleHeader(BaseTime.AddSeconds(45));
        await Assert.That(atHeader).StartsWith("@at ", StringComparison.Ordinal);
        await Assert.That(atHeader).EndsWith("Z", StringComparison.Ordinal);

        await Assert.That(NatsScheduleStore.FormatScheduleTtlHeader(TimeSpan.Zero)).IsEqualTo("1s");
        await Assert.That(NatsScheduleStore.FormatScheduleTtlHeader(TimeSpan.FromMilliseconds(-100))).IsEqualTo("1s");
        await Assert.That(NatsScheduleStore.FormatScheduleTtlHeader(TimeSpan.FromMilliseconds(1200))).IsEqualTo("2s");
        await Assert.That(NatsScheduleStore.FormatScheduleTtlHeader(TimeSpan.FromSeconds(60))).IsEqualTo("60s");
    }

    [Test]
    public async Task NatsScheduleStore_Schedule_Persists_Headers_And_UndoWindowRecord()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsScheduleStore store = new(provisioner, subjects, NatsSerializerFactory.CreateDefault());
            byte[] payload = Encoding.UTF8.GetBytes("{\"release\":\"v1.0.0\"}");
            string scheduleId = $"win-{Guid.NewGuid():N}"[..16];
            string targetSubject = store.ScheduleTargetSubject(scheduleId);
            DateTimeOffset releaseAt = DateTimeOffset.UtcNow.AddMinutes(5);

            UndoWindowRecord record = await store.ScheduleUndoWindowAsync(new ScheduledMessageSpec
            {
                ScheduleId = scheduleId,
                TargetSubject = targetSubject,
                ReleaseAtUtc = releaseAt,
                Ttl = TimeSpan.FromMinutes(10),
                Payload = payload,
            }).ConfigureAwait(false);

            await Assert.That(record.ScheduleId).IsEqualTo(scheduleId);
            await Assert.That(record.TargetSubject).IsEqualTo(targetSubject);
            await Assert.That(record.PayloadSha256).IsEqualTo(UndoWindowRecord.ComputeSha256Hex(payload));
            await Assert.That(record.Cancelled).IsFalse();

            UndoWindowRecord? fetched = await store.GetUndoWindowAsync(scheduleId).ConfigureAwait(false);
            await Assert.That(fetched).IsNotNull();
            await Assert.That(fetched!.PayloadSha256).IsEqualTo(record.PayloadSha256);

            INatsJSStream stream = await provisioner.JetStream
                .GetStreamAsync(subjects.SchedulesStream, request: null)
                .ConfigureAwait(false);
            await Assert.That(stream.Info.Config.AllowMsgSchedules).IsTrue();

            NatsMsg<byte[]> stored = await stream.GetDirectAsync(
                new StreamMsgGetRequest { LastBySubj = store.ScheduleSubject(scheduleId) },
                NatsRawSerializer<byte[]>.Default).ConfigureAwait(false);
            await Assert.That(stored.Headers).IsNotNull();
            await Assert.That(stored.Headers![NatsScheduleStore.ScheduleHeader].ToString())
                .StartsWith("@at ", StringComparison.Ordinal);
            await Assert.That(stored.Headers![NatsScheduleStore.ScheduleTargetHeader].ToString())
                .IsEqualTo(targetSubject);
            await Assert.That(stored.Headers![NatsScheduleStore.ScheduleTtlHeader].ToString())
                .IsEqualTo("600s");
            await Assert.That(stored.Headers![NatsScheduleStore.PayloadSha256Header].ToString())
                .IsEqualTo(record.PayloadSha256);
        }
    }

    [Test]
    public async Task NatsScheduleStore_Cancel_Purges_And_Blocks_VerifyAndRelease()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsScheduleStore store = new(provisioner, subjects, NatsSerializerFactory.CreateDefault());
            byte[] payload = Encoding.UTF8.GetBytes("{\"op\":\"deploy\"}");
            string scheduleId = $"cancel-{Guid.NewGuid():N}"[..18];

            _ = await store.ScheduleUndoWindowAsync(new ScheduledMessageSpec
            {
                ScheduleId = scheduleId,
                TargetSubject = store.ScheduleTargetSubject(scheduleId),
                ReleaseAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
                Payload = payload,
            }).ConfigureAwait(false);

            await Assert.That(await store.CancelUndoWindowAsync("nonexistent-id").ConfigureAwait(false)).IsFalse();
            await Assert.That(await store.CancelUndoWindowAsync(scheduleId).ConfigureAwait(false)).IsTrue();
            await Assert.That(await store.CancelUndoWindowAsync(scheduleId).ConfigureAwait(false)).IsFalse();

            UndoWindowRecord? after = await store.GetUndoWindowAsync(scheduleId).ConfigureAwait(false);
            await Assert.That(after).IsNotNull();
            await Assert.That(after!.Cancelled).IsTrue();

            INatsJSStream stream = await provisioner.JetStream
                .GetStreamAsync(subjects.SchedulesStream, request: null)
                .ConfigureAwait(false);
            NatsMsg<byte[]> probe = await stream.GetDirectAsync(
                new StreamMsgGetRequest { LastBySubj = store.ScheduleSubject(scheduleId) },
                NatsRawSerializer<byte[]>.Default).ConfigureAwait(false);
            await Assert.That(probe.Headers?.Code).IsEqualTo(404);

            bool releasedAfterCancel = await store.VerifyAndReleaseAsync(scheduleId, payload).ConfigureAwait(false);
            await Assert.That(releasedAfterCancel).IsFalse();
        }
    }

    [Test]
    public async Task NatsScheduleStore_VerifyAndRelease_Rejects_Drift_And_Releases_Exact_Bytes()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsScheduleStore store = new(provisioner, subjects, NatsSerializerFactory.CreateDefault());
            byte[] approved = Encoding.UTF8.GetBytes("{\"change\":\"approved\"}");
            byte[] drifted = Encoding.UTF8.GetBytes("{\"change\":\"drifted!\"}");
            string scheduleId = $"rel-{Guid.NewGuid():N}"[..16];
            string targetSubject = store.ScheduleTargetSubject(scheduleId);

            UndoWindowRecord record = await store.ScheduleUndoWindowAsync(new ScheduledMessageSpec
            {
                ScheduleId = scheduleId,
                TargetSubject = targetSubject,
                ReleaseAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
                Payload = approved,
            }).ConfigureAwait(false);

            await Assert.That(await store.VerifyAndReleaseAsync("missing-id", approved).ConfigureAwait(false)).IsFalse();
            await Assert.That(await store.VerifyAndReleaseAsync(scheduleId, drifted).ConfigureAwait(false)).IsFalse();
            await Assert.That(await store.VerifyAndReleaseAsync(scheduleId, approved).ConfigureAwait(false)).IsTrue();

            INatsJSConsumer consumer = await provisioner.JetStream
                .CreateOrUpdateConsumerAsync(subjects.SchedulesStream, new ConsumerConfig($"c-{scheduleId}")
                {
                    FilterSubject = targetSubject,
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                }).ConfigureAwait(false);

            (List<byte[]> received, string? shaHeader) = await DrainBatchAsync(consumer).ConfigureAwait(false);
            await Assert.That(received.Count).IsEqualTo(1);
            await Assert.That(received[0].SequenceEqual(approved)).IsTrue();
            await Assert.That(shaHeader).IsEqualTo(record.PayloadSha256);
        }
    }

    private static async Task<(List<byte[]> Payloads, string? ShaHeader)> DrainBatchAsync(INatsJSConsumer consumer)
    {
        List<byte[]> received = [];
        string? shaHeader = null;
        await foreach (INatsJSMsg<byte[]> msg in consumer
            .FetchNoWaitAsync(
                new NatsJSFetchOpts { MaxMsgs = 4, Expires = TimeSpan.FromSeconds(1) },
                NatsRawSerializer<byte[]>.Default)
            .ConfigureAwait(false))
        {
            if (msg.Data is { } data)
            {
                received.Add(data);
                shaHeader = msg.Headers?[NatsScheduleStore.PayloadSha256Header].ToString();
            }

            await msg.AckAsync().ConfigureAwait(false);
        }

        return (received, shaHeader);
    }

    [Test]
    public async Task NatsScheduleStore_Broker_Delivers_AtSchedule_To_Target_Stream()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsScheduleStore store = new(provisioner, subjects, NatsSerializerFactory.CreateDefault());
            byte[] payload = Encoding.UTF8.GetBytes("{\"scheduled\":true}");
            string scheduleId = $"fire-{Guid.NewGuid():N}"[..16];
            string targetSubject = store.ScheduleTargetSubject(scheduleId);

            _ = await store.ScheduleUndoWindowAsync(new ScheduledMessageSpec
            {
                ScheduleId = scheduleId,
                TargetSubject = targetSubject,
                ReleaseAtUtc = DateTimeOffset.UtcNow.AddSeconds(2),
                Payload = payload,
            }).ConfigureAwait(false);

            INatsJSConsumer consumer = await provisioner.JetStream
                .CreateOrUpdateConsumerAsync(subjects.SchedulesStream, new ConsumerConfig($"c-{scheduleId}")
                {
                    FilterSubject = targetSubject,
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                }).ConfigureAwait(false);

            byte[]? delivered = await PollForScheduledDeliveryAsync(consumer, TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
            await Assert.That(delivered).IsNotNull();
            await Assert.That(delivered!.SequenceEqual(payload)).IsTrue();
        }
    }

    private static async Task<byte[]?> PollForScheduledDeliveryAsync(INatsJSConsumer consumer, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await foreach (INatsJSMsg<byte[]> msg in consumer
                .FetchNoWaitAsync(
                    new NatsJSFetchOpts { MaxMsgs = 1, Expires = TimeSpan.FromSeconds(1) },
                    NatsRawSerializer<byte[]>.Default)
                .ConfigureAwait(false))
            {
                if (msg.Data is { } data)
                {
                    await msg.AckAsync().ConfigureAwait(false);
                    return data;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        }

        return null;
    }
}
