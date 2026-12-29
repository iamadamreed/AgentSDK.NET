using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class GovernorAndWorkQueueTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 17, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task AgentGovernor_Enforces_Depth_FanOut_RosterAcl_And_BudgetCarving()
    {
        AgentGovernor governor = CreateDefaultGovernor();
        AgentPackage coordinator = CreateAgent("coordinator", AgentProviderId.Claude, maxCostUsd: 5.0m, maxDepth: 3);
        AgentPackage coder = CreateAgent("coder", AgentProviderId.Claude, maxCostUsd: 2.0m, maxDepth: 2);
        AgentPackage outsider = CreateAgent("outsider", AgentProviderId.Grok, maxCostUsd: 1.0m, maxDepth: 1);
        SessionId rootSession = new("s-root");

        await Assert.That(governor.AuthorizeSpawn(rootSession, coordinator, coder, 0, 0, 1.5m).Allowed).IsTrue();

        GovernanceDecision deepSpawn = governor.AuthorizeSpawn(rootSession, coordinator, coder, 2, 0, 1.0m);
        await Assert.That(deepSpawn.Allowed).IsFalse();
        await Assert.That(deepSpawn.DenialReason!).Contains("depth", StringComparison.OrdinalIgnoreCase);

        GovernanceDecision wideSpawn = governor.AuthorizeSpawn(rootSession, coordinator, coder, 0, 3, 1.0m);
        await Assert.That(wideSpawn.Allowed).IsFalse();
        await Assert.That(wideSpawn.DenialReason!).Contains("fan-out", StringComparison.OrdinalIgnoreCase);

        GovernanceDecision aclSpawn = governor.AuthorizeSpawn(rootSession, coordinator, outsider, 0, 0, 1.0m);
        await Assert.That(aclSpawn.Allowed).IsFalse();
        await Assert.That(aclSpawn.DenialReason!).Contains("roster ACL", StringComparison.OrdinalIgnoreCase);

        await Assert.That(governor.AuthorizeSpawn(rootSession, coordinator, coder, 0, 0, 0m).Allowed).IsFalse();
        await Assert.That(governor.AuthorizeSpawn(rootSession, coordinator, coder, 0, 0, -0.5m).Allowed).IsFalse();
        await Assert.That(governor.AuthorizeSpawn(rootSession, coordinator, coder, 0, 0, 6.0m).Allowed).IsFalse();
    }

    [Test]
    public async Task AgentGovernor_Enforces_Provenance_SelfSend_HopReset_And_PeerAcl()
    {
        AgentGovernor governor = CreateDefaultGovernor();
        AgentPackage coordinator = CreateAgent("coordinator", AgentProviderId.Claude, maxCostUsd: 5.0m, maxDepth: 3);
        AgentPackage coder = CreateAgent("coder", AgentProviderId.Claude, maxCostUsd: 2.0m, maxDepth: 2);
        SessionId rootSession = new("s-root");
        SessionId peerSession = new("s-peer");
        RunId runId = new("run-gov-1");

        GovernedEnvelope forged = new("m-1", runId, rootSession, "coordinator", peerSession, "reviewer", 1, 0, 1.0m, "hi", BaseTime);
        GovernanceDecision forgedDecision = governor.AuthorizeMessage(forged, sender: coder);
        await Assert.That(forgedDecision.Allowed).IsFalse();
        await Assert.That(forgedDecision.DenialReason!).Contains("Provenance mismatch", StringComparison.Ordinal);

        GovernedEnvelope selfSend = new("m-2", runId, rootSession, "coordinator", rootSession, "coder", 1, 0, 1.0m, "self", BaseTime);
        await Assert.That(governor.AuthorizeMessage(selfSend, coordinator).Allowed).IsFalse();

        GovernedEnvelope exhaustedHops = new("m-3", runId, rootSession, "coordinator", peerSession, "reviewer", 1, 2, 1.0m, "ping", BaseTime);
        GovernanceDecision hopDenied = governor.AuthorizeMessage(exhaustedHops, coordinator);
        await Assert.That(hopDenied.Allowed).IsFalse();
        await Assert.That(hopDenied.DenialReason!).Contains("hop count", StringComparison.OrdinalIgnoreCase);

        GovernedEnvelope reset = AgentGovernor.ResetHopCountForStageOrHuman(exhaustedHops);
        await Assert.That(reset.HopCount).IsEqualTo(0);
        await Assert.That(governor.AuthorizeMessage(reset, coordinator).Allowed).IsTrue();

        GovernedEnvelope disallowedPeer = new("m-4", runId, peerSession, "coder", rootSession, "coordinator", 1, 0, 1.0m, "reply", BaseTime);
        await Assert.That(governor.AuthorizeMessage(disallowedPeer, coder).Allowed).IsFalse();
    }

    private static AgentGovernor CreateDefaultGovernor() => new(new GovernorPolicy
    {
        MaxDepth = 2,
        MaxFanOut = 3,
        MaxHops = 2,
        AllowSelfSend = false,
        AllowedPeerSlugs = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["coordinator"] = new HashSet<string>(StringComparer.Ordinal) { "coder", "reviewer" },
            ["coder"] = new HashSet<string>(StringComparer.Ordinal) { "reviewer" },
        },
    });

    [Test]
    public async Task RunTreeCoordinator_Cascades_Subtree_Cancellation_With_Sibling_Isolation()
    {
        using RunTreeCoordinator coordinator = new();
        SessionId root = new("root");
        SessionId branchA = new("branch-a");
        SessionId branchALeaf = new("branch-a-leaf");
        SessionId branchB = new("branch-b");

        CancellationToken rootToken = coordinator.RegisterSession(root);
        CancellationToken branchAToken = coordinator.RegisterSession(branchA, root);
        CancellationToken leafToken = coordinator.RegisterSession(branchALeaf, branchA);
        CancellationToken branchBToken = coordinator.RegisterSession(branchB, root);

        int cancelledBranch = coordinator.CancelSubtree(branchA, "timeout");
        await Assert.That(cancelledBranch).IsEqualTo(2);
        await Assert.That(branchAToken.IsCancellationRequested).IsTrue();
        await Assert.That(leafToken.IsCancellationRequested).IsTrue();
        await Assert.That(rootToken.IsCancellationRequested).IsFalse();
        await Assert.That(branchBToken.IsCancellationRequested).IsFalse();

        int cancelledRoot = coordinator.CancelSubtree(root, "abort");
        await Assert.That(cancelledRoot).IsEqualTo(2);
        await Assert.That(rootToken.IsCancellationRequested).IsTrue();
        await Assert.That(branchBToken.IsCancellationRequested).IsTrue();

        await Assert.That(coordinator.UnregisterSession(branchALeaf)).IsTrue();
        await Assert.That(coordinator.GetToken(branchALeaf)).IsNull();
    }

    [Test]
    public async Task WorkQueue_HostAffinity_Fails_Over_Only_After_Preferred_Worker_Heartbeat_Expires()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);

        WorkerCapabilityAdvertisement workerA = CreateWorker("worker-a", BaseTime + TimeSpan.FromSeconds(30), [AgentProviderId.Claude]);
        WorkerCapabilityAdvertisement workerB = CreateWorker("worker-b", BaseTime + TimeSpan.FromSeconds(60), [AgentProviderId.Claude]);
        await queue.RegisterWorkerAsync(workerA).ConfigureAwait(false);
        await queue.RegisterWorkerAsync(workerB).ConfigureAwait(false);

        WorkItem item = new()
        {
            Id = "w-aff-1",
            IdempotencyKey = "idem-aff-1",
            RootRunId = new RunId("run-1"),
            PayloadType = "turn",
            PayloadJson = "{}",
            RoutingMode = RoutingMode.HostAffinity,
            PreferredWorkerId = workerA.WorkerId,
            RequiredProvider = AgentProviderId.Claude,
        };
        await queue.EnqueueAsync(item).ConfigureAwait(false);

        // While worker-a heartbeat is healthy, worker-b must not steal it.
        WorkLease? blocked = await queue.TryDequeueAsync(workerB).ConfigureAwait(false);
        await Assert.That(blocked).IsNull();

        // Advance past worker-a heartbeat expiry; worker-b takes over with WasAffinityFailover=true.
        time.Advance(TimeSpan.FromSeconds(31));
        WorkLease? failover = await queue.TryDequeueAsync(workerB).ConfigureAwait(false);
        await Assert.That(failover).IsNotNull();
        await Assert.That(failover!.WorkerId).IsEqualTo(workerB.WorkerId);
        await Assert.That(failover.WasAffinityFailover).IsTrue();
    }

    [Test]
    public async Task WorkQueue_StrictHost_Rejects_Missing_Or_Default_PreferredWorkerId_On_Enqueue()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);

        WorkItem nullPreferred = new()
        {
            Id = "w-strict-null",
            IdempotencyKey = "idem-strict-null",
            RootRunId = new RunId("run-strict"),
            PayloadType = "turn",
            PayloadJson = "{}",
            RoutingMode = RoutingMode.StrictHost,
            PreferredWorkerId = null,
        };

        WorkItem defaultPreferred = nullPreferred with
        {
            Id = "w-strict-default",
            IdempotencyKey = "idem-strict-default",
            PreferredWorkerId = default(WorkerId),
        };

        ArgumentException? nullEx = await Assert.That(async () => await queue.EnqueueAsync(nullPreferred).ConfigureAwait(false))
            .Throws<ArgumentException>();
        await Assert.That(nullEx).IsNotNull();
        await Assert.That(nullEx!.Message).Contains("PreferredWorkerId", StringComparison.Ordinal);
        await Assert.That(nullEx.ParamName).IsEqualTo("item");

        await Assert.That(async () => await queue.EnqueueAsync(defaultPreferred).ConfigureAwait(false))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task WorkQueue_StrictHost_Never_Fails_Over_And_Enforces_Target_Constraints()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);

        WorkerId targetId = new("worker-strict-target");
        WorkerCapabilityAdvertisement otherWorker = CreateStrictWorker("worker-strict-other", BaseTime + TimeSpan.FromMinutes(10), ["gpu"], ["bw-daemon-socket"]);
        await queue.RegisterWorkerAsync(otherWorker).ConfigureAwait(false);

        WorkItem item = new()
        {
            Id = "w-strict-1",
            IdempotencyKey = "idem-strict-1",
            RootRunId = new RunId("run-strict"),
            PayloadType = "turn",
            PayloadJson = "{}",
            RoutingMode = RoutingMode.StrictHost,
            PreferredWorkerId = targetId,
            RequiredProvider = AgentProviderId.Claude,
            PlacementTags = ["gpu"],
            RequiredHostCapabilities = ["bw-daemon-socket"],
        };
        await queue.EnqueueAsync(item).ConfigureAwait(false);

        // Unregistered target: other matching worker must never receive StrictHost work.
        await Assert.That(await queue.TryDequeueAsync(otherWorker).ConfigureAwait(false)).IsNull();

        // Register target with an expiring heartbeat; still blocked for otherWorker even after expiry.
        WorkerCapabilityAdvertisement expiringTarget = CreateStrictWorker(targetId.Value, BaseTime + TimeSpan.FromSeconds(10), ["gpu"], ["bw-daemon-socket"]);
        await queue.RegisterWorkerAsync(expiringTarget).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(20));
        await Assert.That(await queue.TryDequeueAsync(otherWorker).ConfigureAwait(false)).IsNull();

        // Target worker missing required placement tag or host capability must still be rejected.
        WorkerCapabilityAdvertisement missingTagTarget = CreateStrictWorker(targetId.Value, BaseTime + TimeSpan.FromMinutes(5), [], ["bw-daemon-socket"]);
        await Assert.That(await queue.TryDequeueAsync(missingTagTarget).ConfigureAwait(false)).IsNull();

        WorkerCapabilityAdvertisement missingCapTarget = CreateStrictWorker(targetId.Value, BaseTime + TimeSpan.FromMinutes(5), ["gpu"], []);
        await Assert.That(await queue.TryDequeueAsync(missingCapTarget).ConfigureAwait(false)).IsNull();

        // Target refreshes heartbeat with all constraints satisfied: dequeues with WasAffinityFailover == false.
        WorkerCapabilityAdvertisement healthyTarget = expiringTarget with { HeartbeatExpiresAtUtc = BaseTime + TimeSpan.FromMinutes(5) };
        WorkLease? lease = await queue.TryDequeueAsync(healthyTarget).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.WorkerId).IsEqualTo(targetId);
        await Assert.That(lease.WasAffinityFailover).IsFalse();
    }

    private static WorkerCapabilityAdvertisement CreateStrictWorker(
        string workerId,
        DateTimeOffset expiresAtUtc,
        IReadOnlyList<string> placementTags,
        IReadOnlyList<string> hostCapabilities) =>
        CreateWorker(workerId, expiresAtUtc, [AgentProviderId.Claude], hostCapabilities: hostCapabilities) with
        {
            PlacementTags = placementTags,
        };

    [Test]
    public async Task WorkQueue_CapabilityPool_Routes_Bw_Toolchain_And_Daemon_Socket_Capability()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);

        WorkerCapabilityAdvertisement oldBwWorker = CreateWorker(
            "worker-old-bw",
            BaseTime + TimeSpan.FromMinutes(5),
            [AgentProviderId.Claude],
            hostCapabilities: ["bw-daemon-socket"],
            toolchains: [new InstalledToolchain("bw", "2026.2.9", "/usr/bin/bw")]);

        WorkerCapabilityAdvertisement noSocketWorker = CreateWorker(
            "worker-no-sock",
            BaseTime + TimeSpan.FromMinutes(5),
            [AgentProviderId.Claude],
            hostCapabilities: [],
            toolchains: [new InstalledToolchain("bw", "2026.3.2", "/usr/bin/bw")]);

        WorkerCapabilityAdvertisement capableWorker = CreateWorker(
            "worker-capable",
            BaseTime + TimeSpan.FromMinutes(5),
            [AgentProviderId.Claude],
            hostCapabilities: ["bw-daemon-socket"],
            toolchains: [new InstalledToolchain("bw", "2026.3.2", "/usr/bin/bw")]);

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "w-bw-1",
            IdempotencyKey = "idem-bw-1",
            RootRunId = new RunId("run-bw"),
            PayloadType = "secret-task",
            PayloadJson = "{}",
            RoutingMode = RoutingMode.CapabilityPool,
            RequiredHostCapabilities = ["bw-daemon-socket"],
            RequiredToolchains = [new ToolchainSpec("bw", ">=2026.3.0")],
        }).ConfigureAwait(false);

        await Assert.That(await queue.TryDequeueAsync(oldBwWorker).ConfigureAwait(false)).IsNull();
        await Assert.That(await queue.TryDequeueAsync(noSocketWorker).ConfigureAwait(false)).IsNull();

        WorkLease? lease = await queue.TryDequeueAsync(capableWorker).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.WorkerId).IsEqualTo(capableWorker.WorkerId);
    }

    [Test]
    public async Task WorkQueue_Orders_P0_Over_WarmP1_Over_ColdP1_Over_P2()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);
        WorkerCapabilityAdvertisement worker = CreateWorker("worker-prio", BaseTime + TimeSpan.FromMinutes(10), [AgentProviderId.Claude]);

        await queue.EnqueueAsync(CreateLaneItem("p2", WorkPriorityLane.P2BatchFactory)).ConfigureAwait(false);
        await queue.EnqueueAsync(CreateLaneItem("p1-cold", WorkPriorityLane.P1InFlightAndWarmForks)).ConfigureAwait(false);
        await queue.EnqueueAsync(CreateLaneItem("p1-warm-later", WorkPriorityLane.P1InFlightAndWarmForks, BaseTime + TimeSpan.FromMinutes(4))).ConfigureAwait(false);
        await queue.EnqueueAsync(CreateLaneItem("p1-warm-soon", WorkPriorityLane.P1InFlightAndWarmForks, BaseTime + TimeSpan.FromMinutes(1))).ConfigureAwait(false);
        await queue.EnqueueAsync(CreateLaneItem("p0", WorkPriorityLane.P0Interactive)).ConfigureAwait(false);

        List<string> order = [];
        while (await queue.TryDequeueAsync(worker).ConfigureAwait(false) is { } lease)
        {
            order.Add(lease.Item.Id);
            await queue.AckAsync(lease.LeaseId, new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, true)).ConfigureAwait(false);
        }

        await Assert.That(order).IsEquivalentTo(["p0", "p1-warm-soon", "p1-warm-later", "p1-cold", "p2"]);
    }

    [Test]
    public async Task WorkQueue_AckProgress_Keeps_Lease_Alive_While_Expired_Lease_Redelivers_And_DeadLetters()
    {
        FakeTimeProvider time = new(BaseTime);
        List<DeadLetterAdvisory> advisories = [];
        InMemoryWorkQueue queue = new(time, advisory => advisories.Add(advisory));
        WorkerCapabilityAdvertisement worker = CreateWorker("worker-lease", BaseTime + TimeSpan.FromMinutes(10), [AgentProviderId.Claude]);

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "w-lease",
            IdempotencyKey = "idem-lease",
            RootRunId = new RunId("run-lease"),
            PayloadType = "build",
            PayloadJson = "{}",
            AckWait = TimeSpan.FromSeconds(30),
            MaxDeliver = 2,
        }).ConfigureAwait(false);

        WorkLease? first = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.DeliveryAttempt).IsEqualTo(1);

        // Renew lease at t+20s for another 30s (expires at t+50s).
        time.Advance(TimeSpan.FromSeconds(20));
        await Assert.That(await queue.AckProgressAsync(first.LeaseId, TimeSpan.FromSeconds(30)).ConfigureAwait(false)).IsTrue();

        // At t+35s (past original t+30s AckWait), lease must still be alive.
        time.Advance(TimeSpan.FromSeconds(15));
        await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();

        // Advance to t+51s: lease expires and redelivers with DeliveryAttempt == 2.
        time.Advance(TimeSpan.FromSeconds(16));
        WorkLease? second = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.DeliveryAttempt).IsEqualTo(2);

        // Advance past second AckWait: MaxDeliver=2 exhausted -> dead-letter advisory emitted.
        time.Advance(TimeSpan.FromSeconds(31));
        IReadOnlyList<DeadLetterAdvisory> deadLetters = await queue.GetDeadLettersAsync().ConfigureAwait(false);
        await Assert.That(deadLetters.Count).IsEqualTo(1);
        await Assert.That(deadLetters[0].Item.Id).IsEqualTo("w-lease");
        await Assert.That(deadLetters[0].DeliveryAttempts).IsEqualTo(2);
        await Assert.That(advisories.Count).IsEqualTo(1);
    }

    [Test]
    public async Task WorkQueue_Memoizes_Completed_IdempotencyKey_And_Backs_Off_Quota_Until_Reset()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);
        AccountId account = new("acct-1");
        WorkerCapabilityAdvertisement worker = CreateWorker(
            "worker-quota",
            BaseTime + TimeSpan.FromMinutes(30),
            [AgentProviderId.Claude, AgentProviderId.Antigravity]);

        // Throttle Claude account for 5 minutes.
        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, account, BaseTime + TimeSpan.FromMinutes(5)).ConfigureAwait(false);

        WorkItem item = new()
        {
            Id = "w-q-1",
            IdempotencyKey = "idem-q-1",
            RootRunId = new RunId("run-q"),
            PayloadType = "turn",
            PayloadJson = "{}",
            RequiredProvider = AgentProviderId.Claude,
            PreferredAccountId = account,
        };
        await queue.EnqueueAsync(item).ConfigureAwait(false);

        // Still blocked before ResetsAtUtc.
        await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();

        // Item with fallback provider succeeds immediately using Antigravity.
        WorkItem fallbackItem = new()
        {
            Id = "w-q-fb",
            IdempotencyKey = "idem-q-fb",
            RootRunId = new RunId("run-q"),
            PayloadType = "turn",
            PayloadJson = "{}",
            RequiredProvider = AgentProviderId.Claude,
            FallbackProviders = [AgentProviderId.Antigravity],
            PreferredAccountId = account,
        };
        await queue.EnqueueAsync(fallbackItem).ConfigureAwait(false);
        WorkLease? fbLease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(fbLease).IsNotNull();
        await Assert.That(fbLease!.AssignedProvider).IsEqualTo(AgentProviderId.Antigravity);
        await queue.AckAsync(fbLease.LeaseId, new WorkResult(fbLease.Item.Id, fbLease.Item.IdempotencyKey, true, OutputJson: """{"ok":true}""")).ConfigureAwait(false);

        // Re-enqueueing completed idempotency key returns memoized result immediately.
        WorkResult? memoized = await queue.EnqueueAsync(fallbackItem).ConfigureAwait(false);
        await Assert.That(memoized).IsNotNull();
        await Assert.That(memoized!.OutputJson).IsEqualTo("""{"ok":true}""");
        await Assert.That(await queue.TryGetMemoizedResultAsync("idem-q-fb").ConfigureAwait(false)).IsNotNull();

        // Advance past quota reset: original Claude item now dequeues cleanly.
        time.Advance(TimeSpan.FromMinutes(5));
        WorkLease? unblocked = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(unblocked).IsNotNull();
        await Assert.That(unblocked!.Item.Id).IsEqualTo("w-q-1");
        await Assert.That(unblocked.AssignedProvider).IsEqualTo(AgentProviderId.Claude);
    }

    [Test]
    public async Task AntiDeadlock_Ten_YieldAndHibernate_Parents_With_Three_Children_Complete_On_Four_Slot_Pool()
    {
        const int parentCount = 10;
        const int childrenPerParent = 3;
        const int poolCapacity = 4;

        FakeTimeProvider time = new(BaseTime);
        InMemoryWorkQueue queue = new(time);
        WorkerCapabilityAdvertisement[] workers = Enumerable.Range(0, poolCapacity)
            .Select(i => CreateWorker($"slot-{i}", BaseTime + TimeSpan.FromMinutes(10), [AgentProviderId.Claude]))
            .ToArray();

        int[] remainingChildren = new int[parentCount];
        bool[] parentCompleted = new bool[parentCount];
        await SeedParentsAsync(queue, remainingChildren, parentCount, childrenPerParent).ConfigureAwait(false);

        int maxObservedSlots = 0;
        int completedChildren = 0;
        int safetyTicks = 0;

        while (parentCompleted.Any(static done => !done))
        {
            if (++safetyTicks > 500)
            {
                throw new TimeoutException("Anti-deadlock simulation exceeded tick limit.");
            }

            List<WorkLease> running = await DequeueBatchAsync(queue, workers).ConfigureAwait(false);
            await Assert.That(running.Count).IsLessThanOrEqualTo(poolCapacity);
            await Assert.That(running.Count).IsGreaterThan(0);
            maxObservedSlots = Math.Max(maxObservedSlots, running.Count);

            completedChildren += await ProcessAntiDeadlockBatchAsync(
                queue, time, running, remainingChildren, parentCompleted, childrenPerParent).ConfigureAwait(false);
        }

        await Assert.That(completedChildren).IsEqualTo(parentCount * childrenPerParent);
        await Assert.That(parentCompleted.All(static done => done)).IsTrue();
        await Assert.That(maxObservedSlots).IsEqualTo(poolCapacity);
    }

    private static async Task SeedParentsAsync(
        InMemoryWorkQueue queue,
        int[] remainingChildren,
        int parentCount,
        int childrenPerParent)
    {
        for (int p = 0; p < parentCount; p++)
        {
            remainingChildren[p] = childrenPerParent;
            await queue.EnqueueAsync(new WorkItem
            {
                Id = $"parent-{p}-spawn",
                IdempotencyKey = $"idem-parent-{p}-spawn",
                RootRunId = new RunId($"run-{p}"),
                PayloadType = "parent-spawn",
                PayloadJson = p.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Lane = WorkPriorityLane.P2BatchFactory,
            }).ConfigureAwait(false);
        }
    }

    private static async Task<List<WorkLease>> DequeueBatchAsync(
        InMemoryWorkQueue queue,
        WorkerCapabilityAdvertisement[] workers)
    {
        List<WorkLease> running = [];
        foreach (WorkerCapabilityAdvertisement worker in workers)
        {
            if (await queue.TryDequeueAsync(worker).ConfigureAwait(false) is { } lease)
            {
                running.Add(lease);
            }
        }

        return running;
    }

    private static async Task<int> ProcessAntiDeadlockBatchAsync(
        InMemoryWorkQueue queue,
        FakeTimeProvider time,
        List<WorkLease> running,
        int[] remainingChildren,
        bool[] parentCompleted,
        int childrenPerParent)
    {
        int childrenFinished = 0;
        foreach (WorkLease lease in running)
        {
            int parentIdx = int.Parse(lease.Item.PayloadJson, System.Globalization.CultureInfo.InvariantCulture);
            await queue.AckAsync(lease.LeaseId, new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, true)).ConfigureAwait(false);

            if (string.Equals(lease.Item.PayloadType, "parent-spawn", StringComparison.Ordinal))
            {
                for (int c = 0; c < childrenPerParent; c++)
                {
                    await queue.EnqueueAsync(new WorkItem
                    {
                        Id = $"parent-{parentIdx}-child-{c}",
                        IdempotencyKey = $"idem-p-{parentIdx}-c-{c}",
                        RootRunId = new RunId($"run-{parentIdx}"),
                        PayloadType = "child",
                        PayloadJson = lease.Item.PayloadJson,
                        Lane = WorkPriorityLane.P1InFlightAndWarmForks,
                    }).ConfigureAwait(false);
                }
            }
            else if (string.Equals(lease.Item.PayloadType, "child", StringComparison.Ordinal))
            {
                childrenFinished++;
                if (Interlocked.Decrement(ref remainingChildren[parentIdx]) == 0)
                {
                    await queue.EnqueueAsync(new WorkItem
                    {
                        Id = $"parent-{parentIdx}-resume",
                        IdempotencyKey = $"idem-parent-{parentIdx}-resume",
                        RootRunId = new RunId($"run-{parentIdx}"),
                        PayloadType = "parent-resume",
                        PayloadJson = lease.Item.PayloadJson,
                        Lane = WorkPriorityLane.P1InFlightAndWarmForks,
                        CacheWarmUntilUtc = time.GetUtcNow() + TimeSpan.FromMinutes(4),
                    }).ConfigureAwait(false);
                }
            }
            else
            {
                parentCompleted[parentIdx] = true;
            }
        }

        return childrenFinished;
    }

    private static AgentPackage CreateAgent(string slug, AgentProviderId provider, decimal maxCostUsd, int maxDepth) => new()
    {
        Slug = slug,
        Version = "1.0.0",
        DisplayName = slug,
        Description = slug,
        SystemPrompt = slug,
        Model = new ModelIntent(ModelTier.BalancedCoding, PreferredProvider: provider),
        Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
        Budgets = new BudgetSpec { MaxCostUsd = maxCostUsd },
        Subagents = new SubagentPolicySpec
        {
            AllowDelegation = true,
            AllowCrossModelDelegation = true,
            MaxDepth = maxDepth,
        },
    };

    private static WorkerCapabilityAdvertisement CreateWorker(
        string id,
        DateTimeOffset heartbeatExpiresAtUtc,
        IReadOnlyList<AgentProviderId> providers,
        IReadOnlyList<string>? hostCapabilities = null,
        IReadOnlyList<InstalledToolchain>? toolchains = null) => new()
        {
            WorkerId = new WorkerId(id),
            HeartbeatExpiresAtUtc = heartbeatExpiresAtUtc,
            MaxConcurrency = 4,
            ActiveSlots = 0,
            SupportedProviders = providers,
            HostCapabilities = hostCapabilities ?? [],
            InstalledToolchains = toolchains ?? [],
        };

    private static WorkItem CreateLaneItem(string id, WorkPriorityLane lane, DateTimeOffset? warmUntilUtc = null) => new()
    {
        Id = id,
        IdempotencyKey = $"idem-{id}",
        RootRunId = new RunId("run-prio"),
        PayloadType = "turn",
        PayloadJson = "{}",
        Lane = lane,
        CacheWarmUntilUtc = warmUntilUtc,
    };
}
