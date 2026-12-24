using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Nats.Fabric;
using AgentSdk.WorkQueue;
using NATS.Client.JetStream.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class FabricSpecAndSubjectTests
{
    [Test]
    public async Task StreamSpec_Valid_With_Explicit_Limits_And_Unlimited_Sentinels_Passes()
    {
        StreamSpec spec = CreateValidStreamSpec() with
        {
            MaxAge = FabricLimits.UnlimitedDuration,
            MaxBytes = FabricLimits.Unlimited,
            MaxMsgs = FabricLimits.Unlimited,
            MaxMsgSize = -1,
            Replicas = 3,
        };

        spec.Validate();
        StreamConfig cfg = spec.ToStreamConfig();

        await Assert.That(cfg.Name).IsEqualTo("AG_FX");
        await Assert.That(cfg.MaxAge).IsEqualTo(TimeSpan.Zero);
        await Assert.That(cfg.MaxBytes).IsEqualTo(-1L);
        await Assert.That(cfg.MaxMsgs).IsEqualTo(-1L);
        await Assert.That(cfg.MaxMsgSize).IsEqualTo(-1);
        await Assert.That(cfg.DuplicateWindow).IsEqualTo(TimeSpan.FromMinutes(2));
        await Assert.That(cfg.NumReplicas).IsEqualTo(3);
        await Assert.That(cfg.AllowDirect).IsTrue();
    }

    [Test]
    public async Task StreamSpec_Rejects_Omitted_Or_Invalid_Values()
    {
        await Assert.That(() => (CreateValidStreamSpec() with { Name = " " }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { Subjects = [] }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { MaxAge = TimeSpan.Zero }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { MaxBytes = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { MaxMsgs = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { MaxMsgSize = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { DuplicatesWindow = TimeSpan.Zero }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { DuplicatesWindow = TimeSpan.FromSeconds(-1) }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { Replicas = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (CreateValidStreamSpec() with { Replicas = 2 }).Validate())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task KvBucketSpec_Validates_Fail_Closed()
    {
        KvBucketSpec valid = new()
        {
            Bucket = "AG_SESSIONS",
            History = 5,
            MaxValueSize = 1024 * 1024,
            MaxBytes = FabricLimits.Unlimited,
            Ttl = FabricLimits.UnlimitedDuration,
            Storage = StreamStorage.Memory,
            Replicas = 1,
        };
        valid.Validate();
        await Assert.That(valid.ToKvConfig().Bucket).IsEqualTo("AG_SESSIONS");

        await Assert.That(() => (valid with { Bucket = "" }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { History = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { History = 65 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { MaxValueSize = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { MaxBytes = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { Ttl = TimeSpan.Zero }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { Replicas = 2 }).Validate())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ObjectStoreBucketSpec_Validates_Fail_Closed()
    {
        ObjectStoreBucketSpec valid = new()
        {
            Bucket = "AG_ARTIFACTS",
            MaxBytes = 64 * 1024 * 1024,
            Ttl = TimeSpan.FromHours(1),
            Storage = StreamStorage.File,
            Replicas = 1,
        };
        valid.Validate();
        await Assert.That(valid.ToObjConfig().Bucket).IsEqualTo("AG_ARTIFACTS");

        await Assert.That(() => (valid with { Bucket = " " }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { MaxBytes = 0 }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { Ttl = TimeSpan.Zero }).Validate())
            .Throws<InvalidOperationException>();

        await Assert.That(() => (valid with { Replicas = 2 }).Validate())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SubjectRegistry_Isolates_Prefixes_And_Sanitizes_Tokens()
    {
        SubjectRegistry alpha = new("tenant/a.1");
        SubjectRegistry beta = new("tenant-b");

        await Assert.That(alpha.SubjectPrefix).IsEqualTo("tenant_a_1");
        await Assert.That(alpha.StreamPrefix).IsEqualTo("TENANT_A_1");
        await Assert.That(alpha.WorkQueueStream).IsEqualTo("TENANT_A_1_FX");
        await Assert.That(beta.WorkQueueStream).IsEqualTo("TENANT-B_FX");
        await Assert.That(alpha.SessionsBucket).IsNotEqualTo(beta.SessionsBucket);

        await Assert.That(SubjectRegistry.SanitizeToken("sess:one.two/three")).IsEqualTo("sess_one_two_three");
        await Assert.That(SubjectRegistry.SanitizeToken("wrk.01>east")).IsEqualTo("wrk_01_east");

        SessionId sid = new("sess-one_two");
        await Assert.That(alpha.SessionEventStream(sid)).IsEqualTo("TENANT_A_1_EV_sess-one_two");
        await Assert.That(alpha.SessionEventSubject(sid)).IsEqualTo("tenant_a_1.ev.sess-one_two");
        await Assert.That(alpha.SessionOperationSubject(sid, "send")).IsEqualTo("tenant_a_1.session.sess-one_two.send");

        WorkerId wid = new("wrk-01_east");
        await Assert.That(alpha.WorkQueueHostSubject(wid, WorkPriorityLane.P0Interactive))
            .IsEqualTo("tenant_a_1.fx.host.wrk-01_east.p0");
        await Assert.That(alpha.WorkQueuePoolSubject("prod", "linux", "claude", WorkPriorityLane.P1InFlightAndWarmForks))
            .IsEqualTo("tenant_a_1.fx.pool.prod.linux.claude.p1");
        await Assert.That(alpha.WorkQueuePoolSubject("prod", "linux", "claude", WorkPriorityLane.P2BatchFactory))
            .IsEqualTo("tenant_a_1.fx.pool.prod.linux.claude.p2");
        await Assert.That(alpha.MaxDeliveriesAdvisorySubject())
            .IsEqualTo("$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES.TENANT_A_1_FX.>");
    }

    private static StreamSpec CreateValidStreamSpec() => new()
    {
        Name = "AG_FX",
        Subjects = ["ag.fx.>"],
        Storage = StreamStorage.Memory,
        Retention = StreamRetention.WorkQueue,
        Discard = StreamDiscard.New,
        MaxAge = TimeSpan.FromDays(1),
        MaxBytes = 1024 * 1024,
        MaxMsgs = 1000,
        MaxMsgSize = 64 * 1024,
        DuplicatesWindow = TimeSpan.FromMinutes(2),
        Replicas = 1,
    };
}
