using System.Collections.Concurrent;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.BehaviorTree;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Orchestration;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Worker.Execution;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using AgentSdk.WorkQueue.Payloads;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using NATS.Client.JetStream;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M11LeaderlessStatechartAndFactoryTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NatsBehaviorTreeRunCoordinator_Leaderless_Occ_Fold_Snapshot_And_LostAck_Recovery()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            BehaviorTreeDefinition def = BuildLinearFactoryDefinition();
            RunId runId = new($"run-occ-{Guid.NewGuid():N}"[..16]);

            NatsBehaviorTreeRunCoordinator coordA = new(provisioner, subjects, serializer, timeProvider: clock, snapshotEveryNEvents: 2);
            NatsBehaviorTreeRunCoordinator coordB = new(provisioner, subjects, serializer, timeProvider: clock, snapshotEveryNEvents: 2);

            ulong firstSeq = await coordA
                .AppendInputAsync(runId, def, new BehaviorInput("PLAN_READY"), expectedLastSubjectSequence: 0, inputId: "evt-plan-1")
                .ConfigureAwait(false);
            ulong recoveredSeq = await coordB
                .AppendInputAsync(runId, def, new BehaviorInput("PLAN_READY"), expectedLastSubjectSequence: 0, inputId: "evt-plan-1")
                .ConfigureAwait(false);

            await Assert.That(recoveredSeq).IsEqualTo(firstSeq);

            Task<(ulong Sequence, BehaviorState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)> raceA =
                coordA.StepAndAppendAsync(runId, def, new BehaviorInput("PLAN_APPROVED"), inputId: "evt-approve-a");
            Task<(ulong Sequence, BehaviorState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)> raceB =
                coordB.StepAndAppendAsync(runId, def, new BehaviorInput("PLAN_APPROVED"), inputId: "evt-approve-b");

            var results = await Task.WhenAll(raceA, raceB).ConfigureAwait(false);
            await Assert.That(results.Count(static r => !r.WasRejected)).IsEqualTo(1);
            await Assert.That(results.Count(static r => r.WasRejected)).IsEqualTo(1);

            NatsRunSnapshotRecord? snapshot = await coordB.TryLoadSnapshotAsync(runId).ConfigureAwait(false);
            await Assert.That(snapshot).IsNotNull();
            await Assert.That(snapshot!.LastFoldedSequence).IsGreaterThanOrEqualTo(2UL);

            (BehaviorState folded, ulong lastSeq, _) = await coordB.FoldAsync(runId, def).ConfigureAwait(false);
            await Assert.That(folded.ActiveLeaves.Any(static l => string.Equals(l.LeafId, "Implementing", StringComparison.Ordinal))).IsTrue();
            await Assert.That(lastSeq).IsEqualTo(snapshot.LastFoldedSequence);

            BehaviorState staleState = new BehaviorTreeEngine().Start(def).State;
            bool overwrote = await coordA.SaveSnapshotAsync(runId, def, 1UL, staleState, CancellationToken.None).ConfigureAwait(false);
            await Assert.That(overwrote).IsFalse();
        }
    }

    [Test]
    public async Task NatsRunCoordinator_Generic_Reducer_Emits_CancelAgent_And_RoundTrips_Large_Snapshot()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            BehaviorTreeDefinition def = BuildLinearFactoryDefinition();
            IBehaviorFlow flow = new BehaviorTreeEngine().Compile(def);
            NatsRunCoordinator<BehaviorState, BehaviorInput> coord = new(provisioner, subjects, serializer, flow, timeProvider: clock);

            RunId runId = new($"run-big-{Guid.NewGuid():N}"[..16]);
            Dictionary<string, string> largeVars = new(StringComparer.Ordinal)
            {
                ["blob"] = new string('A', 6000),
            };
            BehaviorState largeState = flow.Start(initialBudgetUsd: 10m, initialVariables: largeVars).State;
            bool saved = await coord.SaveSnapshotAsync(runId, 1UL, largeState).ConfigureAwait(false);
            await Assert.That(saved).IsTrue();

            (BehaviorState folded, ulong lastSeq, _) = await coord.FoldAsync(runId).ConfigureAwait(false);
            await Assert.That(lastSeq).IsEqualTo(1UL);
            await Assert.That(folded.Variables["blob"].Length).IsEqualTo(6000);

            IReadOnlyList<WorkItem> cancelItems = NatsRunCoordinator<BehaviorState, BehaviorInput>.BuildEffectWorkItems(
                runId,
                sequence: 5UL,
                [new CancelAgentEffect("worker-leaf", "sibling won")]);
            await Assert.That(cancelItems.Count).IsEqualTo(1);
            await Assert.That(cancelItems[0].PayloadType).IsEqualTo(AgentWorkItemExecutor.CancelAgentPayloadType);
            await Assert.That(cancelItems[0].Lane).IsEqualTo(WorkPriorityLane.P0Interactive);
        }
    }

    [Test]
    public async Task NatsBehaviorTreeRunCoordinator_Emits_Deterministic_Deduped_Effect_WorkItems()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsWorkerRegistry workers = new(conn, provisioner, subjects, serializer, clock);
            NatsWorkQueue queue = new(conn, provisioner, subjects, workers, serializer, clock, options: options);
            await using (queue.ConfigureAwait(false))
            {
                NatsBehaviorTreeRunCoordinator coordinator = new(provisioner, subjects, serializer, workQueue: queue, timeProvider: clock);
                BehaviorTreeDefinition def = BuildLinearFactoryDefinition();
                RunId runId = new($"run-fx-{Guid.NewGuid():N}"[..15]);

                var step = await coordinator
                    .StepAndAppendAsync(runId, def, new BehaviorInput("PLAN_READY"), inputId: "plan-ready")
                    .ConfigureAwait(false);

                await Assert.That(step.WasRejected).IsFalse();
                await Assert.That(step.EffectWorkItems.Count).IsEqualTo(1);

                string expected0 = $"fx-{runId.Value}-{step.Sequence}-0";
                await Assert.That(step.EffectWorkItems[0].IdempotencyKey).IsEqualTo(expected0);
                await Assert.That(step.EffectWorkItems[0].PayloadType).IsEqualTo(AgentWorkItemExecutor.EvaluateGatePayloadType);

                await queue.EnqueueAsync(step.EffectWorkItems[0]).ConfigureAwait(false);
                INatsJSStream fxStream = await provisioner.JetStream.GetStreamAsync(subjects.WorkQueueStream).ConfigureAwait(false);
                await Assert.That(fxStream.Info.State.Messages).IsEqualTo(1L);
            }
        }
    }

    [Test]
    public async Task NatsHumanGateBusHandler_Replays_LastPerSubject_With_Fidelity_And_Resolves_Via_P0()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsWorkerRegistry workers = new(conn, provisioner, subjects, serializer, clock);
            NatsWorkQueue queue = new(conn, provisioner, subjects, workers, serializer, clock, options: options);
            await using (queue.ConfigureAwait(false))
            {
                NatsGovernanceLedger ledger = new(conn, provisioner, subjects, serializer, timeProvider: clock);
                RunId runId = new($"run-gate-{Guid.NewGuid():N}"[..16]);
                SessionId hibernatedSession = new($"sid-hib-{Guid.NewGuid():N}"[..16]);

                await ledger.GetOrCreateAsync(runId, initialBudgetUsd: 10m).ConfigureAwait(false);
                int hops = await ledger.IncrementHopCountAsync(runId, hibernatedSession).ConfigureAwait(false);
                await Assert.That(hops).IsEqualTo(1);

                int idCounter = 0;
                NatsHumanGateBusHandler gateHandler = new(
                    provisioner,
                    subjects,
                    serializer,
                    queue,
                    ledger,
                    runIdResolver: (_, _) => Task.FromResult(runId),
                    interactionIdFactory: () => $"gate-{Interlocked.Increment(ref idCounter)}",
                    timeProvider: clock);

                HumanGateYieldResult question = await gateHandler
                    .AskHumanAsync(
                        hibernatedSession,
                        "Select deployment tier",
                        [new HumanQuestionOption("dev", "Development"), new HumanQuestionOption("prod", "Production")],
                        allowFreeText: false)
                    .ConfigureAwait(false);

                const string dagJson = """{"nodes":["plan","code","verify"],"edges":[["plan","code"],["code","verify"]]}""";
                HumanGateYieldResult plan = await gateHandler
                    .SubmitPlanAsync(hibernatedSession, "Factory Plan", "# Steps\n1. Implement", dagJson)
                    .ConfigureAwait(false);

                await AssertPendingReplayFidelityAsync(gateHandler, runId, question.InteractionId, plan.InteractionId, dagJson)
                    .ConfigureAwait(false);
                await AssertResolvedReplayAndHopResetAsync(gateHandler, ledger, runId, hibernatedSession, plan.InteractionId, dagJson)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task AssertPendingReplayFidelityAsync(
        NatsHumanGateBusHandler gateHandler,
        RunId runId,
        string questionId,
        string planId,
        string dagJson)
    {
        IReadOnlyList<NatsHumanGateRecord> replayedPending =
            await gateHandler.ReplayLatestGatesAsync(runId).ConfigureAwait(false);
        await Assert.That(replayedPending.Count).IsEqualTo(2);

        NatsHumanGateRecord qRecord = replayedPending.Single(r => string.Equals(r.InteractionId, questionId, StringComparison.Ordinal));
        NatsHumanGateRecord pRecord = replayedPending.Single(r => string.Equals(r.InteractionId, planId, StringComparison.Ordinal));
        await Assert.That(qRecord.AllowFreeText).IsFalse();
        await Assert.That(qRecord.Options!.Count).IsEqualTo(2);
        await Assert.That(pRecord.TaskDagJson).IsEqualTo(dagJson);
        await Assert.That(pRecord.Status).IsEqualTo("pending");
    }

    private static async Task AssertResolvedReplayAndHopResetAsync(
        NatsHumanGateBusHandler gateHandler,
        NatsGovernanceLedger ledger,
        RunId runId,
        SessionId hibernatedSession,
        string planId,
        string dagJson)
    {
        (NatsHumanGateRecord resolved, WorkItem? p0Item) = await gateHandler
            .ResolveInteractionAsync(
                runId,
                hibernatedSession,
                new InteractionResolution
                {
                    InteractionId = planId,
                    Outcome = "approved",
                    ResolvedBy = "operator",
                    FeedbackJson = """{"note":"proceed"}""",
                },
                resetHopCount: true)
            .ConfigureAwait(false);

        await Assert.That(resolved.Status).IsEqualTo("resolved");
        await Assert.That(resolved.TaskDagJson).IsEqualTo(dagJson);
        await Assert.That(p0Item).IsNotNull();
        await Assert.That(p0Item!.Lane).IsEqualTo(WorkPriorityLane.P0Interactive);
        await Assert.That(p0Item.PayloadType).IsEqualTo(AgentWorkItemExecutor.ResolveInteractionPayloadType);

        GovernanceRunState? ledgerAfter = await ledger.TryGetAsync(runId).ConfigureAwait(false);
        await Assert.That(ledgerAfter!.HopCountBySession[hibernatedSession.Value]).IsEqualTo(0);
    }

    [Test]
    public async Task NatsGovernanceLedger_Enforces_CrossHost_Budget_Depth_FanOut_Hops_And_Subtree_Cancel()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connA = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        NatsConnection connB = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connA.ConfigureAwait(false))
        await using (connB.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisionerA) =
                NatsBrokerFixture.CreateIsolatedFabric(connA);
            await provisionerA.ProvisionAsync().ConfigureAwait(false);

            NatsFabricProvisioner provisionerB = new(connB, options, subjects);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);

            NatsGovernanceLedger hostA = new(connA, provisionerA, subjects, serializer, timeProvider: clock);
            NatsGovernanceLedger hostB = new(connB, provisionerB, subjects, serializer, timeProvider: clock);

            RunId runId = new($"run-gov-{Guid.NewGuid():N}"[..15]);
            SessionId parent = new($"sid-par-{Guid.NewGuid():N}"[..15]);
            SessionId child = new($"sid-chd-{Guid.NewGuid():N}"[..15]);

            await VerifyCrossHostQuotasAsync(hostA, hostB, runId, parent, child).ConfigureAwait(false);
            await VerifySubtreeCancelBroadcastAsync(connB, subjects, hostA, hostB, runId, parent, child).ConfigureAwait(false);
        }
    }

    private static async Task VerifyCrossHostQuotasAsync(
        NatsGovernanceLedger hostA,
        NatsGovernanceLedger hostB,
        RunId runId,
        SessionId parent,
        SessionId child)
    {
        await hostA.GetOrCreateAsync(runId, initialBudgetUsd: 5.0m, maxDepth: 2, maxFanOut: 2).ConfigureAwait(false);

        GovernanceDecision depthDenied = await hostB.TryReserveSpawnAsync(runId, parent, currentDepth: 2, requestedBudgetUsd: 1m).ConfigureAwait(false);
        await Assert.That(depthDenied.Allowed).IsFalse();

        GovernanceDecision r1 = await hostA.TryReserveSpawnAsync(runId, parent, currentDepth: 0, requestedBudgetUsd: 2.0m).ConfigureAwait(false);
        GovernanceDecision r2 = await hostB.TryReserveSpawnAsync(runId, parent, currentDepth: 0, requestedBudgetUsd: 2.5m).ConfigureAwait(false);
        GovernanceDecision fanOutDenied = await hostA.TryReserveSpawnAsync(runId, parent, currentDepth: 0, requestedBudgetUsd: 0.1m).ConfigureAwait(false);

        await Assert.That(r1.Allowed).IsTrue();
        await Assert.That(r2.Allowed).IsTrue();
        await Assert.That(fanOutDenied.Allowed).IsFalse();

        await hostB.ReleaseChildAsync(runId, parent).ConfigureAwait(false);
        GovernanceDecision budgetDenied = await hostA.TryReserveSpawnAsync(runId, parent, currentDepth: 0, requestedBudgetUsd: 1.0m).ConfigureAwait(false);
        await Assert.That(budgetDenied.Allowed).IsFalse();

        int turns = await hostB.AddSpentTurnsAsync(runId, deltaTurns: 3).ConfigureAwait(false);
        await Assert.That(turns).IsEqualTo(3);

        int hop1 = await hostA.IncrementHopCountAsync(runId, child).ConfigureAwait(false);
        int hop2 = await hostB.IncrementHopCountAsync(runId, child).ConfigureAwait(false);
        await Assert.That(hop1).IsEqualTo(1);
        await Assert.That(hop2).IsEqualTo(2);

        await hostA.ResetHopCountAsync(runId, child).ConfigureAwait(false);
    }

    private static async Task VerifySubtreeCancelBroadcastAsync(
        NatsConnection connB,
        SubjectRegistry subjects,
        NatsGovernanceLedger hostA,
        NatsGovernanceLedger hostB,
        RunId runId,
        SessionId parent,
        SessionId child)
    {
        ConcurrentQueue<string> cancelledSubjects = new();
        using CancellationTokenSource watchCts = new(TimeSpan.FromSeconds(5));
        INatsSub<byte[]> parentCancelSub = await connB
            .SubscribeCoreAsync<byte[]>(subjects.RunCancelSubject(parent), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: watchCts.Token)
            .ConfigureAwait(false);
        INatsSub<byte[]> childCancelSub = await connB
            .SubscribeCoreAsync<byte[]>(subjects.RunCancelSubject(child), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: watchCts.Token)
            .ConfigureAwait(false);
        await using (parentCancelSub.ConfigureAwait(false))
        await using (childCancelSub.ConfigureAwait(false))
        {
            await connB.PingAsync(watchCts.Token).ConfigureAwait(false);
            Task parentWait = ReadFirstSubjectAsync(parentCancelSub, cancelledSubjects, watchCts.Token);
            Task childWait = ReadFirstSubjectAsync(childCancelSub, cancelledSubjects, watchCts.Token);

            await hostA.CancelRunAsync(runId, "operator_abort").ConfigureAwait(false);
            await Task.WhenAll(parentWait, childWait).ConfigureAwait(false);
        }

        GovernanceRunState? finalState = await hostB.TryGetAsync(runId).ConfigureAwait(false);
        await Assert.That(finalState!.IsCancelled).IsTrue();
        await Assert.That(finalState.CancelReason).IsEqualTo("operator_abort");
        await Assert.That(cancelledSubjects.Contains(subjects.RunCancelSubject(parent), StringComparer.Ordinal)).IsTrue();
        await Assert.That(cancelledSubjects.Contains(subjects.RunCancelSubject(child), StringComparer.Ordinal)).IsTrue();
    }

    private static Task ReadFirstSubjectAsync(INatsSub<byte[]> sub, ConcurrentQueue<string> target, CancellationToken ct) =>
        Task.Run(async () =>
        {
            await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
            {
                target.Enqueue(msg.Subject);
                break;
            }
        }, ct);

    [Test]
    public async Task EndToEnd_Factory_Flow_Runs_Through_Coordinator_WorkQueue_And_AgentWorkItemExecutor()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsWorkerRegistry workers = new(conn, provisioner, subjects, serializer, clock);
            NatsWorkQueue queue = new(conn, provisioner, subjects, workers, serializer, clock, options: options);
            await using (queue.ConfigureAwait(false))
            {
                NatsGovernanceLedger ledger = new(conn, provisioner, subjects, serializer, timeProvider: clock);
                NatsBehaviorTreeRunCoordinator coordinator = new(provisioner, subjects, serializer, workQueue: queue, timeProvider: clock);
                RunId runId = new($"run-e2e-{Guid.NewGuid():N}"[..15]);
                SessionId sessionId = new($"sid-e2e-{Guid.NewGuid():N}"[..15]);

                await ledger.GetOrCreateAsync(runId, initialBudgetUsd: 20m).ConfigureAwait(false);
                _ = await ledger.IncrementHopCountAsync(runId, sessionId).ConfigureAwait(false);

                List<string> executed = [];
                AgentWorkItemExecutor executor = BuildFactoryExecutor(executed, ledger, clock);
                WorkerCapabilityAdvertisement worker = new()
                {
                    WorkerId = new WorkerId("factory-worker-1"),
                    MaxConcurrency = 8,
                    HeartbeatExpiresAtUtc = clock.GetUtcNow().AddMinutes(5),
                };
                await queue.RegisterWorkerAsync(worker).ConfigureAwait(false);

                BehaviorTreeDefinition def = BuildLinearFactoryDefinition();
                await DriveFactoryScenarioAsync(coordinator, queue, provisioner, subjects, serializer, clock, runId, sessionId, def)
                    .ConfigureAwait(false);

                while (await queue.TryDequeueAsync(worker).ConfigureAwait(false) is { } lease)
                {
                    WorkResult result = await executor.ExecuteAsync(lease).ConfigureAwait(false);
                    await Assert.That(result.Succeeded).IsTrue();
                    await queue.AckAsync(lease.LeaseId, result).ConfigureAwait(false);
                }

                await AssertFactoryOutcomesAsync(executed, ledger, coordinator, runId, sessionId, def).ConfigureAwait(false);
            }
        }
    }

    private static AgentWorkItemExecutor BuildFactoryExecutor(List<string> executed, IGovernanceLedger ledger, TimeProvider clock) =>
        new(
            new TypedWorkItemHandlers
            {
                OnSpawnAgent = (lease, payload, _) => RecordAndSucceedAsync(executed, $"spawn:{payload.AgentSlug}", lease),
                OnCancelAgent = (lease, payload, _) => RecordAndSucceedAsync(executed, $"cancel:{payload.NodeId}", lease),
                OnEvaluateGate = (lease, payload, _) => RecordAndSucceedAsync(executed, $"gate:{payload.GateName}", lease),
                OnParkForHuman = (lease, _, _) => RecordAndSucceedAsync(executed, "park", lease),
                OnEscalate = (lease, _, _) => RecordAndSucceedAsync(executed, "escalate", lease),
                OnCompleteRun = (lease, payload, _) => RecordAndSucceedAsync(executed, $"complete:{payload.Outcome}", lease),
                OnSubagentSpawn = (lease, _, _) => RecordAndSucceedAsync(executed, "subagent.spawn", lease),
                OnSubagentFork = (lease, _, _) => RecordAndSucceedAsync(executed, "subagent.fork", lease),
                OnWakeInbox = (lease, _, _) => RecordAndSucceedAsync(executed, "session.wake_inbox", lease),
                OnResolveInteraction = (lease, payload, _) => RecordAndSucceedAsync(executed, $"resolve:{payload.Outcome}", lease),
            },
            governanceLedger: ledger,
            timeProvider: clock);

    private static Task<WorkResult> RecordAndSucceedAsync(List<string> executed, string label, WorkLease lease)
    {
        executed.Add(label);
        return Task.FromResult(new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true));
    }

    private static async Task DriveFactoryScenarioAsync(
        NatsBehaviorTreeRunCoordinator coordinator,
        NatsWorkQueue queue,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider clock,
        RunId runId,
        SessionId sessionId,
        BehaviorTreeDefinition def)
    {
        _ = await coordinator.StepAndAppendAsync(runId, def, new BehaviorInput("PLAN_READY")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new BehaviorInput("PARK")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new BehaviorInput("RESUME")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new BehaviorInput("PLAN_APPROVED")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new BehaviorInput("DONE")).ConfigureAwait(false);

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "sub-1",
            IdempotencyKey = "sub-1",
            RootRunId = runId,
            Lane = WorkPriorityLane.P2BatchFactory,
            PayloadType = AgentWorkItemExecutor.SubagentSpawnPayloadType,
            PayloadJson = "{}",
        }).ConfigureAwait(false);
        await queue.EnqueueAsync(new WorkItem
        {
            Id = "fork-1",
            IdempotencyKey = "fork-1",
            RootRunId = runId,
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            PayloadType = AgentWorkItemExecutor.SubagentForkPayloadType,
            PayloadJson = "{}",
        }).ConfigureAwait(false);
        await queue.EnqueueAsync(new WorkItem
        {
            Id = "wake-1",
            IdempotencyKey = "wake-1",
            RootRunId = runId,
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            PayloadType = AgentWorkItemExecutor.WakeInboxPayloadType,
            PayloadJson = "{}",
        }).ConfigureAwait(false);

        NatsHumanGateBusHandler gateHandler = new(provisioner, subjects, serializer, queue, timeProvider: clock);
        _ = await gateHandler
            .ResolveInteractionAsync(runId, sessionId, new InteractionResolution { InteractionId = "gate-e2e", Outcome = "approved" }, resetHopCount: true)
            .ConfigureAwait(false);
    }

    private static async Task AssertFactoryOutcomesAsync(
        List<string> executed,
        NatsGovernanceLedger ledger,
        NatsBehaviorTreeRunCoordinator coordinator,
        RunId runId,
        SessionId sessionId,
        BehaviorTreeDefinition def)
    {
        await Assert.That(executed).Contains("gate:plan_gate");
        await Assert.That(executed).Contains("park");
        await Assert.That(executed).Contains("spawn:coder");
        await Assert.That(executed).Contains("complete:done");
        await Assert.That(executed).Contains("subagent.spawn");
        await Assert.That(executed).Contains("subagent.fork");
        await Assert.That(executed).Contains("session.wake_inbox");
        await Assert.That(executed).Contains("resolve:approved");

        GovernanceRunState? govAfter = await ledger.TryGetAsync(runId).ConfigureAwait(false);
        await Assert.That(govAfter!.HopCountBySession[sessionId.Value]).IsEqualTo(0);

        (BehaviorState finalState, _, _) = await coordinator.FoldAsync(runId, def).ConfigureAwait(false);
        await Assert.That(finalState.IsCompleted).IsTrue();
    }

    [Test]
    public async Task StepOwnership_Supports_Crud_EpochFencing_NewSessionRetry_And_Clear()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            FakeTimeProvider clock = new(BaseTime);
            NatsBehaviorTreeRunCoordinator coord = new(provisioner, subjects, NatsSerializerFactory.CreateDefault(), timeProvider: clock);
            RunId runId = new($"run-own-{Guid.NewGuid():N}"[..16]);

            await Assert.That(await coord.TryGetStepOwnershipAsync(runId, "coder-leaf").ConfigureAwait(false)).IsNull();

            bool recorded = await coord.RecordStepOwnershipAsync(runId, "coder-leaf", new SessionId("sid-1"), new WorkerId("w-1"), workerEpoch: 3).ConfigureAwait(false);
            await Assert.That(recorded).IsTrue();

            bool fenced = await coord.RecordStepOwnershipAsync(runId, "coder-leaf", new SessionId("sid-1"), new WorkerId("w-stale"), workerEpoch: 2).ConfigureAwait(false);
            await Assert.That(fenced).IsFalse();

            NatsRunStepOwnershipRecord? afterFence = await coord.TryGetStepOwnershipAsync(runId, "coder-leaf").ConfigureAwait(false);
            await Assert.That(afterFence).IsNotNull();
            await Assert.That(afterFence!.OwnerWorkerId).IsEqualTo("w-1");
            await Assert.That(afterFence.WorkerEpoch).IsEqualTo(3UL);

            // New session in a BT retry loop overwrites even at epoch 0/1.
            bool retryOverwrote = await coord.RecordStepOwnershipAsync(runId, "coder-leaf", new SessionId("sid-2"), new WorkerId("w-2"), workerEpoch: 0).ConfigureAwait(false);
            await Assert.That(retryOverwrote).IsTrue();

            await coord.ClearStepOwnershipAsync(runId, "coder-leaf").ConfigureAwait(false);
            await Assert.That(await coord.TryGetStepOwnershipAsync(runId, "coder-leaf").ConfigureAwait(false)).IsNull();

            bool reRecorded = await coord.RecordStepOwnershipAsync(runId, "coder-leaf", new SessionId("sid-3"), new WorkerId("w-3"), workerEpoch: 1).ConfigureAwait(false);
            await Assert.That(reRecorded).IsTrue();
            NatsRunStepOwnershipRecord? finalRec = await coord.TryGetStepOwnershipAsync(runId, "coder-leaf").ConfigureAwait(false);
            await Assert.That(finalRec!.SessionId).IsEqualTo("sid-3");
            await Assert.That(finalRec.OwnerWorkerId).IsEqualTo("w-3");
        }
    }

    [Test]
    public async Task StepAndAppendAsync_Enriches_Package_Placement_WarmAffinity_Gate_Cancel_And_Enricher()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            FakeTimeProvider clock = new(BaseTime);
            InMemoryCapabilityRegistry caps = new();
            caps.RegisterAgent(BuildTestAgentPackage());

            List<string> enricherSeen = [];
            NatsRunCoordinatorOptions coordOptions = new()
            {
                CapabilityRegistry = caps,
                WarmAffinityCacheWindow = TimeSpan.FromMinutes(7),
                WorkItemEnricher = (item, effect, _) =>
                {
                    enricherSeen.Add($"{effect.GetType().Name}:{item.PayloadType}");
                    return ValueTask.FromResult(effect is EvaluateGateEffect
                        ? item with { MaxDeliver = 9 }
                        : item);
                },
            };

            NatsBehaviorTreeRunCoordinator coord = new(
                provisioner,
                subjects,
                NatsSerializerFactory.CreateDefault(),
                timeProvider: clock,
                options: coordOptions);

            await VerifyEnrichmentLayersAsync(coord, clock, enricherSeen).ConfigureAwait(false);
        }
    }

    private static async Task VerifyEnrichmentLayersAsync(
        NatsBehaviorTreeRunCoordinator coord,
        FakeTimeProvider clock,
        List<string> enricherSeen)
    {
        RunId runId = new($"run-enr-{Guid.NewGuid():N}"[..16]);
        await coord.RecordStepOwnershipAsync(runId, "ResumeLeaf", new SessionId("sid-res"), new WorkerId("w-owner"), workerEpoch: 2).ConfigureAwait(false);
        await coord.RecordStepOwnershipAsync(runId, "CancelLeaf", new SessionId("sid-can"), new WorkerId("w-can"), workerEpoch: 4).ConfigureAwait(false);

        BehaviorTreeDefinition def = BuildEnrichmentTestDefinition();
        var step1 = await coord.StepAndAppendAsync(runId, def, new BehaviorInput("GO_RESUME")).ConfigureAwait(false);
        WorkItem resumeItem = step1.EffectWorkItems.Single();
        await Assert.That(resumeItem.Lane).IsEqualTo(WorkPriorityLane.P1InFlightAndWarmForks);
        await Assert.That(resumeItem.RoutingMode).IsEqualTo(RoutingMode.HostAffinity);
        await Assert.That(resumeItem.PreferredWorkerId).IsEqualTo(new WorkerId("w-owner"));
        await Assert.That(resumeItem.CacheWarmUntilUtc).IsEqualTo(clock.GetUtcNow().AddMinutes(7));
        await Assert.That(resumeItem.PlacementTags).IsEquivalentTo(["pkg-tag", "shared", "node-tag"]);
        await Assert.That(resumeItem.RequiredHostCapabilities).IsEquivalentTo(["docker"]);
        await Assert.That(resumeItem.RequiredToolchains).IsEquivalentTo([new ToolchainSpec("dotnet", ">=10.0.0")]);
        await Assert.That(resumeItem.RequiredProvider).IsEqualTo(AgentProviderId.Claude);
        await Assert.That(resumeItem.FallbackProviders).IsEquivalentTo([AgentProviderId.Grok]);

        var step2 = await coord.StepAndAppendAsync(runId, def, new BehaviorInput("GO_GATE")).ConfigureAwait(false);
        WorkItem gateItem = step2.EffectWorkItems.Single();
        await Assert.That(gateItem.PayloadType).IsEqualTo(AgentWorkItemExecutor.EvaluateGatePayloadType);
        await Assert.That(gateItem.RoutingMode).IsEqualTo(RoutingMode.StrictHost);
        await Assert.That(gateItem.PreferredWorkerId).IsEqualTo(new WorkerId("w-gate"));
        await Assert.That(gateItem.PlacementTags).IsEquivalentTo(["ci"]);
        await Assert.That(gateItem.RequiredHostCapabilities).IsEquivalentTo(["nvme"]);
        await Assert.That(gateItem.MaxDeliver).IsEqualTo(9);

        var enterRace = await coord.StepAndAppendAsync(runId, def, new BehaviorInput("GATE_OK")).ConfigureAwait(false);
        await Assert.That(enterRace.WasRejected).IsFalse();

        var step3 = await coord.StepAndAppendAsync(runId, def, new BehaviorInput("WIN_OTHER")).ConfigureAwait(false);
        await Assert.That(step3.WasRejected).IsFalse();
        WorkItem cancelItem = step3.EffectWorkItems.Single(static i => string.Equals(i.PayloadType, AgentWorkItemExecutor.CancelAgentPayloadType, StringComparison.Ordinal));
        await Assert.That(cancelItem.RoutingMode).IsEqualTo(RoutingMode.HostAffinity);
        await Assert.That(cancelItem.PreferredWorkerId).IsEqualTo(new WorkerId("w-can"));
        CancelAgentWorkPayload cancelPayload = WorkItemPayloadSerializer.DeserializeCancelAgent(cancelItem.PayloadJson);
        await Assert.That(cancelPayload.SessionId).IsEqualTo("sid-can");
        await Assert.That(cancelPayload.OwnerWorkerId).IsEqualTo("w-can");

        await Assert.That(enricherSeen).Contains("SpawnAgentEffect:fx.spawn_agent");
        await Assert.That(enricherSeen).Contains("EvaluateGateEffect:fx.evaluate_gate");
        await Assert.That(enricherSeen).Contains("CancelAgentEffect:fx.cancel_agent");
    }

    private static AgentPackage BuildTestAgentPackage() => new()
    {
        Slug = "coder",
        Version = "1.0.0",
        DisplayName = "Coder",
        Description = "Coding agent",
        SystemPrompt = "Write clean code.",
        Model = new ModelIntent(
            ModelTier.BalancedCoding,
            PreferredProvider: AgentProviderId.Claude,
            FallbackOrder: [AgentProviderId.Grok]),
        Tools = new ToolPolicySpec(),
        PlacementTags = ["pkg-tag", "shared"],
        RequiredToolchains = [new ToolchainSpec("dotnet", ">=10.0.0")],
    };

    private static BehaviorTreeDefinition BuildEnrichmentTestDefinition() => Bt.Tree(
        "enrichment-test",
        Bt.Select(
            id: "root",
            children:
            [
                Bt.Sequence(
                    id: "main",
                    children:
                    [
                        Bt.Agent("starter", id: "Start", doneCue: "GO_RESUME", failCue: "FAIL"),
                        Bt.Agent(
                            "coder",
                            id: "ResumeLeaf",
                            sessionMode: "resume",
                            doneCue: "GO_GATE",
                            failCue: "FAIL",
                            placement: new NodePlacementSpec
                            {
                                PlacementTags = ["shared", "node-tag"],
                                RequiredHostCapabilities = ["docker"],
                            }),
                        Bt.Gate(
                            "ci_gate",
                            id: "GateLeaf",
                            passCue: "GATE_OK",
                            failCue: "FAIL",
                            placement: new NodePlacementSpec
                            {
                                TargetWorkerId = new WorkerId("w-gate"),
                                StrictTarget = true,
                                PlacementTags = ["ci"],
                                RequiredHostCapabilities = ["nvme"],
                            }),
                        Bt.Parallel(
                            join: ParallelJoinMode.Any,
                            id: "Race",
                            children:
                            [
                                Bt.Agent("coder", id: "CancelLeaf", doneCue: "WIN_CANCEL", failCue: "FAIL"),
                                Bt.Agent("coder", id: "OtherLeaf", doneCue: "WIN_OTHER", failCue: "FAIL"),
                            ]),
                    ]),
            ]));

    private static BehaviorTreeDefinition BuildLinearFactoryDefinition() => Bt.Tree(
        "factory-issue-flow",
        Bt.Select(
            id: "root",
            children:
            [
                Bt.When("RESUME", FlowDirective.Resume),
                Bt.When("PARK", FlowDirective.Park, reason: "human pause"),
                Bt.Sequence(
                    id: "pipeline",
                    children:
                    [
                        Bt.Agent("planner", id: "Planning", doneCue: "PLAN_READY", failCue: "PLAN_FAIL"),
                        Bt.Await(
                            gateName: "plan_gate",
                            reason: "Approve implementation plan",
                            id: "PlanReview",
                            branches: [Bt.When("PLAN_APPROVED", FlowDirective.Succeed)]),
                        Bt.Agent("coder", id: "Implementing", doneCue: "DONE", failCue: "FAIL"),
                    ]),
            ]));
}
