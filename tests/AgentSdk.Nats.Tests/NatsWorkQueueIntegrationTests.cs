using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Capabilities.Tools;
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

public sealed class NatsWorkQueueIntegrationTests
{
    [Test]
    public async Task Capability_SemVer_Toolchain_And_HostCapability_Placement_Filters_Workers()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, NatsSerializerFactory.CreateDefault(), options: options);
            await using (queue.ConfigureAwait(false))
            {
                DateTimeOffset expires = DateTimeOffset.UtcNow.AddMinutes(5);
                WorkerCapabilityAdvertisement underpowered = CreateWorker("w-old", [AgentProviderId.Claude], expires) with
                {
                    PlacementTags = ["linux"],
                    InstalledToolchains = [new InstalledToolchain("dotnet", "9.0.100", "/usr/bin/dotnet")],
                };
                WorkerCapabilityAdvertisement qualified = CreateWorker("w-qualified", [AgentProviderId.Claude], expires) with
                {
                    PlacementTags = ["linux"],
                    HostCapabilities = ["bw-daemon-socket"],
                    InstalledToolchains = [new InstalledToolchain("dotnet", "11.0.100", "/usr/bin/dotnet")],
                };

                await queue.RegisterWorkerAsync(underpowered).ConfigureAwait(false);
                await queue.RegisterWorkerAsync(qualified).ConfigureAwait(false);
                await queue.EnqueueAsync(new WorkItem
                {
                    Id = "cap-item",
                    IdempotencyKey = "cap-idem",
                    RootRunId = new RunId("run-cap"),
                    PayloadType = "build",
                    PayloadJson = "{}",
                    RequiredProvider = AgentProviderId.Claude,
                    PlacementTags = ["linux"],
                    RequiredHostCapabilities = ["bw-daemon-socket"],
                    RequiredToolchains = [new ToolchainSpec("dotnet", ">=10.0.0")],
                }).ConfigureAwait(false);

                await Assert.That(await queue.TryDequeueAsync(underpowered).ConfigureAwait(false)).IsNull();

                WorkLease? lease = await queue.TryDequeueAsync(qualified).ConfigureAwait(false);
                await Assert.That(lease).IsNotNull();
                await Assert.That(lease!.WorkerId).IsEqualTo(qualified.WorkerId);
                await queue.AckAsync(lease.LeaseId, new WorkResult("cap-item", "cap-idem", Succeeded: true)).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task Priority_Lanes_Order_P0_Before_Warm_P1_Before_Cold_P1_Before_P2_And_Memoize_Idempotency()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, NatsSerializerFactory.CreateDefault(), options: options);
            await using (queue.ConfigureAwait(false))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                WorkerCapabilityAdvertisement worker = CreateWorker("w-prio", [AgentProviderId.Claude], now.AddMinutes(5)) with { MaxConcurrency = 4 };
                await queue.RegisterWorkerAsync(worker).ConfigureAwait(false);

                await EnqueuePrioritySamplesAsync(queue, now).ConfigureAwait(false);

                List<string> order = [];
                for (int i = 0; i < 4; i++)
                {
                    WorkLease? lease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
                    await Assert.That(lease).IsNotNull();
                    order.Add(lease!.Item.Id);
                    await queue.AckAsync(lease.LeaseId, new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true, OutputJson: $"\"{lease.Item.Id}\"")).ConfigureAwait(false);
                }

                await Assert.That(string.Join(",", order)).IsEqualTo("p0,p1-warm,p1-cold,p2");
                await Assert.That(order).IsEquivalentTo(["p0", "p1-warm", "p1-cold", "p2"]);

                WorkResult? memo = await queue.EnqueueAsync(new WorkItem { Id = "p0-dup", IdempotencyKey = "k-p0", RootRunId = new RunId("r"), Lane = WorkPriorityLane.P0Interactive, PayloadType = "t", PayloadJson = "{}" }).ConfigureAwait(false);
                await Assert.That(memo).IsNotNull();
                await Assert.That(memo!.OutputJson).IsEqualTo("\"p0\"");
            }
        }
    }

    [Test]
    public async Task HostAffinity_Routes_To_Preferred_And_Fails_Over_When_Heartbeat_Expires()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, NatsSerializerFactory.CreateDefault(), options: options);
            await using (queue.ConfigureAwait(false))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                WorkerCapabilityAdvertisement primary = CreateWorker("w-primary", [AgentProviderId.Claude], now.AddMinutes(5));
                WorkerCapabilityAdvertisement backup = CreateWorker("w-backup", [AgentProviderId.Claude], now.AddMinutes(5));

                await queue.RegisterWorkerAsync(primary).ConfigureAwait(false);
                await queue.RegisterWorkerAsync(backup).ConfigureAwait(false);

                await queue.EnqueueAsync(new WorkItem
                {
                    Id = "aff-1",
                    IdempotencyKey = "aff-k1",
                    RootRunId = new RunId("r-aff"),
                    RoutingMode = RoutingMode.HostAffinity,
                    PreferredWorkerId = primary.WorkerId,
                    PayloadType = "t",
                    PayloadJson = "{}",
                }).ConfigureAwait(false);

                await Assert.That(await queue.TryDequeueAsync(backup).ConfigureAwait(false)).IsNull();

                await queue.RegisterWorkerAsync(primary with { HeartbeatExpiresAtUtc = now.AddSeconds(-1) }).ConfigureAwait(false);

                WorkLease? failoverLease = await queue.TryDequeueAsync(backup).ConfigureAwait(false);
                await Assert.That(failoverLease).IsNotNull();
                await Assert.That(failoverLease!.WorkerId).IsEqualTo(backup.WorkerId);
                await Assert.That(failoverLease.WasAffinityFailover).IsTrue();
                await queue.AckAsync(failoverLease.LeaseId, new WorkResult("aff-1", "aff-k1", Succeeded: true)).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task AckProgress_Keeps_Lease_Alive_Beyond_AckWait_And_Abandoned_Lease_Redelivers()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(
                conn,
                opts =>
                {
                    opts.DefaultAckWait = TimeSpan.FromMilliseconds(1200);
                    opts.AckProgressInterval = TimeSpan.FromMilliseconds(150);
                });
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer);
            WorkerCapabilityAdvertisement worker = CreateWorker("w-lease", [AgentProviderId.Claude], DateTimeOffset.UtcNow.AddMinutes(5)) with { MaxConcurrency = 2 };
            await workerRegistry.UpsertHeartbeatAsync(worker).ConfigureAwait(false);

            await VerifyAckProgressSurvivalAsync(conn, provisioner, subjects, workerRegistry, serializer, options, worker).ConfigureAwait(false);
            await VerifyCrashRedeliveryAsync(conn, provisioner, subjects, workerRegistry, serializer, options, worker).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Poison_Message_Exhausts_MaxDeliver_To_DeadLetter_Without_Stalling_Healthy_Item()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            List<DeadLetterAdvisory> advisories = [];
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsWorkQueue queue = new(
                conn,
                provisioner,
                subjects,
                workerRegistry,
                NatsSerializerFactory.CreateDefault(),
                onDeadLetter: dlq =>
                {
                    lock (advisories)
                    {
                        advisories.Add(dlq);
                    }
                },
                options: options);
            await using (queue.ConfigureAwait(false))
            {
                await VerifyPoisonDeadLetterFlowAsync(queue, advisories).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task Server_MaxDeliveries_Advisory_Listener_Captures_Poison_Item()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            TaskCompletionSource<DeadLetterAdvisory> dlqReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, NatsSerializerFactory.CreateDefault(), onDeadLetter: dlq => dlqReceived.TrySetResult(dlq), options: options);
            await using (queue.ConfigureAwait(false))
            {
                await queue.StartAdvisoryListenerAsync().ConfigureAwait(false);
                WorkerCapabilityAdvertisement worker = CreateWorker("w-adv", [AgentProviderId.Claude], DateTimeOffset.UtcNow.AddMinutes(5));
                await queue.RegisterWorkerAsync(worker).ConfigureAwait(false);

                await queue.EnqueueAsync(new WorkItem
                {
                    Id = "server-poison",
                    IdempotencyKey = "server-poison-k",
                    RootRunId = new RunId("r-adv"),
                    PayloadType = "poison",
                    PayloadJson = "{}",
                    MaxDeliver = 15,
                }).ConfigureAwait(false);

                for (int attempt = 1; attempt <= 10; attempt++)
                {
                    WorkLease? lease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
                    await Assert.That(lease).IsNotNull();
                    await queue.NackAsync(lease!.LeaseId, $"nak-{attempt}").ConfigureAwait(false);
                }

                // Trigger JetStream delivery-#11 check against ConsumerConfig.MaxDeliver = 10 to emit the advisory.
                WorkLease? exhausted = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
                await Assert.That(exhausted).IsNull();

                DeadLetterAdvisory advisory = await dlqReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Assert.That(advisory.Item.Id).IsEqualTo("server-poison");
                await Assert.That(advisory.DeliveryAttempts).IsGreaterThanOrEqualTo(10);
            }
        }
    }

    [Test]
    public async Task ReportAccountQuota_Steers_Work_And_AdmissionController_Gates_Dequeue()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            ToggleAdmissionController admission = new() { Allow = false };
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, NatsSerializerFactory.CreateDefault(), options: options, admissionController: admission);
            await using (queue.ConfigureAwait(false))
            {
                await VerifyQuotaSteeringAndAdmissionAsync(queue, admission).ConfigureAwait(false);
            }
        }
    }

    private static async Task EnqueuePrioritySamplesAsync(NatsWorkQueue queue, DateTimeOffset now)
    {
        await queue.EnqueueAsync(new WorkItem { Id = "p2", IdempotencyKey = "k-p2", RootRunId = new RunId("r"), Lane = WorkPriorityLane.P2BatchFactory, PayloadType = "t", PayloadJson = "{}" }).ConfigureAwait(false);
        await queue.EnqueueAsync(new WorkItem { Id = "p1-cold", IdempotencyKey = "k-p1c", RootRunId = new RunId("r"), Lane = WorkPriorityLane.P1InFlightAndWarmForks, PayloadType = "t", PayloadJson = "{}" }).ConfigureAwait(false);
        await queue.EnqueueAsync(new WorkItem { Id = "p1-warm", IdempotencyKey = "k-p1w", RootRunId = new RunId("r"), Lane = WorkPriorityLane.P1InFlightAndWarmForks, CacheWarmUntilUtc = now.AddMinutes(4), PayloadType = "t", PayloadJson = "{}" }).ConfigureAwait(false);
        await queue.EnqueueAsync(new WorkItem { Id = "p0", IdempotencyKey = "k-p0", RootRunId = new RunId("r"), Lane = WorkPriorityLane.P0Interactive, PayloadType = "t", PayloadJson = "{}" }).ConfigureAwait(false);
    }

    private static async Task VerifyAckProgressSurvivalAsync(
        NatsConnection conn,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        NatsWorkerRegistry workerRegistry,
        IAgentSerializer serializer,
        NatsFabricOptions options,
        WorkerCapabilityAdvertisement worker)
    {
        NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, serializer, options: options);
        await using (queue.ConfigureAwait(false))
        {
            await queue.EnqueueAsync(new WorkItem
            {
                Id = "long-item",
                IdempotencyKey = "long-k",
                RootRunId = new RunId("r-lease"),
                PayloadType = "slow",
                PayloadJson = "{}",
                AckWait = TimeSpan.FromMilliseconds(1200),
            }).ConfigureAwait(false);

            WorkLease? lease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
            await Assert.That(lease).IsNotNull();
            await Task.Delay(TimeSpan.FromMilliseconds(1800)).ConfigureAwait(false);
            await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();
            await Assert.That(await queue.AckAsync(lease!.LeaseId, new WorkResult("long-item", "long-k", Succeeded: true)).ConfigureAwait(false)).IsTrue();
        }
    }

    private static async Task VerifyCrashRedeliveryAsync(
        NatsConnection conn,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        NatsWorkerRegistry workerRegistry,
        IAgentSerializer serializer,
        NatsFabricOptions options,
        WorkerCapabilityAdvertisement worker)
    {
        NatsWorkQueue crashingQueue = new(conn, provisioner, subjects, workerRegistry, serializer, options: options);
        await using (crashingQueue.ConfigureAwait(false))
        {
            await crashingQueue.EnqueueAsync(new WorkItem
            {
                Id = "crash-item",
                IdempotencyKey = "crash-k",
                RootRunId = new RunId("r-crash"),
                PayloadType = "work",
                PayloadJson = "{}",
                AckWait = TimeSpan.FromMilliseconds(1200),
            }).ConfigureAwait(false);

            WorkLease? firstLease = await crashingQueue.TryDequeueAsync(worker).ConfigureAwait(false);
            await Assert.That(firstLease).IsNotNull();
            await Assert.That(firstLease!.DeliveryAttempt).IsEqualTo(1);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);

        NatsWorkQueue recoveryQueue = new(conn, provisioner, subjects, workerRegistry, serializer, options: options);
        await using (recoveryQueue.ConfigureAwait(false))
        {
            WorkLease? redelivered = await recoveryQueue.TryDequeueAsync(worker).ConfigureAwait(false);
            await Assert.That(redelivered).IsNotNull();
            await Assert.That(redelivered!.Item.Id).IsEqualTo("crash-item");
            await Assert.That(redelivered.DeliveryAttempt).IsGreaterThanOrEqualTo(2);
            await recoveryQueue.AckAsync(redelivered.LeaseId, new WorkResult("crash-item", "crash-k", Succeeded: true)).ConfigureAwait(false);
        }
    }

    private static async Task VerifyPoisonDeadLetterFlowAsync(NatsWorkQueue queue, List<DeadLetterAdvisory> advisories)
    {
        WorkerCapabilityAdvertisement worker = CreateWorker("w-dlq", [AgentProviderId.Claude], DateTimeOffset.UtcNow.AddMinutes(5));
        await queue.RegisterWorkerAsync(worker).ConfigureAwait(false);

        await queue.EnqueueAsync(new WorkItem { Id = "poison-item", IdempotencyKey = "poison-k", RootRunId = new RunId("r-dlq"), Lane = WorkPriorityLane.P0Interactive, PayloadType = "poison", PayloadJson = "{}", MaxDeliver = 2 }).ConfigureAwait(false);
        await queue.EnqueueAsync(new WorkItem { Id = "healthy-item", IdempotencyKey = "healthy-k", RootRunId = new RunId("r-dlq"), Lane = WorkPriorityLane.P2BatchFactory, PayloadType = "healthy", PayloadJson = "{}", MaxDeliver = 3 }).ConfigureAwait(false);

        WorkLease? a1 = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(a1!.Item.Id).IsEqualTo("poison-item");
        await queue.NackAsync(a1.LeaseId, "boom-1").ConfigureAwait(false);

        WorkLease? a2 = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(a2!.Item.Id).IsEqualTo("poison-item");
        await Assert.That(a2.DeliveryAttempt).IsEqualTo(2);
        await queue.NackAsync(a2.LeaseId, "boom-2").ConfigureAwait(false);

        WorkLease? healthy = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(healthy).IsNotNull();
        await Assert.That(healthy!.Item.Id).IsEqualTo("healthy-item");
        await queue.AckAsync(healthy.LeaseId, new WorkResult("healthy-item", "healthy-k", Succeeded: true)).ConfigureAwait(false);

        IReadOnlyList<DeadLetterAdvisory> dlqList = await queue.GetDeadLettersAsync().ConfigureAwait(false);
        await Assert.That(dlqList.Count).IsEqualTo(1);
        await Assert.That(dlqList[0].Item.Id).IsEqualTo("poison-item");
        await Assert.That(advisories.Count).IsEqualTo(1);
    }

    private static async Task VerifyQuotaSteeringAndAdmissionAsync(NatsWorkQueue queue, ToggleAdmissionController admission)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AccountId throttledAccount = new("acct-throttled");
        WorkerCapabilityAdvertisement claudeWorker = CreateWorker("w-claude", [AgentProviderId.Claude], now.AddMinutes(5));
        WorkerCapabilityAdvertisement grokWorker = CreateWorker("w-grok", [AgentProviderId.Grok], now.AddMinutes(5));
        await queue.RegisterWorkerAsync(claudeWorker).ConfigureAwait(false);
        await queue.RegisterWorkerAsync(grokWorker).ConfigureAwait(false);

        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, throttledAccount, now.AddMinutes(10)).ConfigureAwait(false);

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "quota-item",
            IdempotencyKey = "quota-k",
            RootRunId = new RunId("r-quota"),
            PayloadType = "turn",
            PayloadJson = "{}",
            RequiredProvider = AgentProviderId.Claude,
            FallbackProviders = [AgentProviderId.Grok],
            PreferredAccountId = throttledAccount,
        }).ConfigureAwait(false);

        await Assert.That(await queue.TryDequeueAsync(grokWorker).ConfigureAwait(false)).IsNull();

        admission.Allow = true;
        await Assert.That(await queue.TryDequeueAsync(claudeWorker).ConfigureAwait(false)).IsNull();
        await Assert.That(admission.ReleaseCount).IsEqualTo(1);

        WorkLease? lease = await queue.TryDequeueAsync(grokWorker).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.AssignedProvider).IsEqualTo(AgentProviderId.Grok);
        await queue.AckAsync(lease.LeaseId, new WorkResult("quota-item", "quota-k", Succeeded: true)).ConfigureAwait(false);
        await Assert.That(admission.ReleaseCount).IsEqualTo(2);
    }

    [Test]
    public async Task StrictHost_Rejects_Missing_Worker_Pins_Strictly_Survives_Offline_Polls_And_Enforces_Target_Constraints()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            List<DeadLetterAdvisory> advisories = [];
            FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 4, 0, 0, TimeSpan.Zero));
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault(), clock);
            NatsWorkQueue queue = new(
                conn,
                provisioner,
                subjects,
                workerRegistry,
                NatsSerializerFactory.CreateDefault(),
                timeProvider: clock,
                onDeadLetter: dlq =>
                {
                    lock (advisories)
                    {
                        advisories.Add(dlq);
                    }
                },
                options: options);
            await using (queue.ConfigureAwait(false))
            {
                await VerifyStrictHostValidationAndPinningAsync(queue, subjects, clock, advisories).ConfigureAwait(false);
            }
        }
    }

    private static async Task VerifyStrictHostValidationAndPinningAsync(
        NatsWorkQueue queue,
        SubjectRegistry subjects,
        FakeTimeProvider clock,
        List<DeadLetterAdvisory> advisories)
    {
        await Assert.That(subjects.WorkQueueStrictHostSubject(new WorkerId("w-target"), WorkPriorityLane.P1InFlightAndWarmForks))
            .IsEqualTo($"{subjects.SubjectPrefix}.fx.host.w-target.p1_strict");

        await Assert.That(async () => await queue.EnqueueAsync(new WorkItem
        {
            Id = "strict-no-worker",
            IdempotencyKey = "strict-no-worker-k",
            RootRunId = new RunId("r-strict"),
            RoutingMode = RoutingMode.StrictHost,
            PayloadType = "turn",
            PayloadJson = "{}",
        }).ConfigureAwait(false)).Throws<ArgumentException>();

        await Assert.That(async () => await queue.EnqueueAsync(new WorkItem
        {
            Id = "strict-default-worker",
            IdempotencyKey = "strict-default-worker-k",
            RootRunId = new RunId("r-strict"),
            RoutingMode = RoutingMode.StrictHost,
            PreferredWorkerId = default(WorkerId),
            PayloadType = "turn",
            PayloadJson = "{}",
        }).ConfigureAwait(false)).Throws<ArgumentException>();

        await VerifyStrictHostOfflineSurvivalAndTargetChecksAsync(queue, clock, advisories).ConfigureAwait(false);
    }

    private static async Task VerifyStrictHostOfflineSurvivalAndTargetChecksAsync(
        NatsWorkQueue queue,
        FakeTimeProvider clock,
        List<DeadLetterAdvisory> advisories)
    {
        DateTimeOffset now = clock.GetUtcNow();
        WorkerCapabilityAdvertisement targetOffline = CreateWorker("w-target", [AgentProviderId.Claude], now.AddSeconds(-5));
        WorkerCapabilityAdvertisement otherWorker = CreateWorker("w-other", [AgentProviderId.Claude], now.AddMinutes(30)) with
        {
            PlacementTags = ["gpu"],
            HostCapabilities = ["docker"],
        };
        AccountId throttled = new("acct-strict-throttled");
        await queue.RegisterWorkerAsync(targetOffline).ConfigureAwait(false);
        await queue.RegisterWorkerAsync(otherWorker).ConfigureAwait(false);
        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, throttled, now.AddMinutes(10)).ConfigureAwait(false);

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "strict-1",
            IdempotencyKey = "strict-k1",
            RootRunId = new RunId("r-strict"),
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            RoutingMode = RoutingMode.StrictHost,
            PreferredWorkerId = targetOffline.WorkerId,
            RequiredProvider = AgentProviderId.Claude,
            PreferredAccountId = throttled,
            PlacementTags = ["gpu"],
            RequiredHostCapabilities = ["docker"],
            PayloadType = "turn",
            PayloadJson = "{}",
            MaxDeliver = 3,
        }).ConfigureAwait(false);

        for (int poll = 0; poll < 12; poll++)
        {
            await Assert.That(await queue.TryDequeueAsync(otherWorker).ConfigureAwait(false)).IsNull();
        }

        await Assert.That(advisories.Count).IsEqualTo(0);
        await Assert.That((await queue.GetDeadLettersAsync().ConfigureAwait(false)).Count).IsEqualTo(0);

        // Target online without matching tags/capabilities or with active quota throttle must not dequeue.
        WorkerCapabilityAdvertisement targetNoTags = CreateWorker("w-target", [AgentProviderId.Claude], now.AddMinutes(30));
        await queue.RegisterWorkerAsync(targetNoTags).ConfigureAwait(false);
        await Assert.That(await queue.TryDequeueAsync(targetNoTags).ConfigureAwait(false)).IsNull();

        WorkerCapabilityAdvertisement targetQualified = targetNoTags with
        {
            PlacementTags = ["gpu"],
            HostCapabilities = ["docker"],
        };
        await queue.RegisterWorkerAsync(targetQualified).ConfigureAwait(false);
        await Assert.That(await queue.TryDequeueAsync(targetQualified).ConfigureAwait(false)).IsNull();

        // Advance past quota reset; target should now receive delivery attempt 1 with WasAffinityFailover == false.
        clock.Advance(TimeSpan.FromMinutes(11));
        WorkLease? lease = await queue.TryDequeueAsync(targetQualified).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.WorkerId).IsEqualTo(targetQualified.WorkerId);
        await Assert.That(lease.WasAffinityFailover).IsFalse();
        await Assert.That(lease.DeliveryAttempt).IsEqualTo(1);
        await queue.AckAsync(lease.LeaseId, new WorkResult("strict-1", "strict-k1", Succeeded: true)).ConfigureAwait(false);
    }

    private static WorkerCapabilityAdvertisement CreateWorker(string id, IReadOnlyList<AgentProviderId> providers, DateTimeOffset expires) => new()
    {
        WorkerId = new WorkerId(id),
        SupportedProviders = providers,
        HeartbeatExpiresAtUtc = expires,
    };

    private sealed class ToggleAdmissionController : IHostAdmissionController
    {
        public bool Allow { get; set; }

        public int ReleaseCount { get; private set; }

        public ValueTask<AdmissionDecision> TryAdmitProcessAsync(string workingDirectory, string? tempDirectory, CancellationToken ct = default) =>
            ValueTask.FromResult(Allow
                ? new AdmissionDecision(Admitted: true)
                : new AdmissionDecision(Admitted: false, RejectionReason: "test backpressure"));

        public void ReleaseProcessSlot() => ReleaseCount++;
    }
}
