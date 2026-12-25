using System.Collections.Concurrent;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Orchestration;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Statechart;
using AgentSdk.Worker.Execution;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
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
    public async Task NatsStatechartRunCoordinator_Leaderless_Occ_Fold_Snapshot_And_LostAck_Recovery()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            MachineDefinition def = BuildLinearFactoryDefinition();
            RunId runId = new($"run-occ-{Guid.NewGuid():N}"[..16]);

            NatsStatechartRunCoordinator coordA = new(provisioner, subjects, serializer, timeProvider: clock, snapshotEveryNEvents: 2);
            NatsStatechartRunCoordinator coordB = new(provisioner, subjects, serializer, timeProvider: clock, snapshotEveryNEvents: 2);

            // Seed initial transition with an explicit inputId to verify lost-ack recovery.
            ulong firstSeq = await coordA
                .AppendInputAsync(runId, def, new MachineInput("PLAN_READY"), expectedLastSubjectSequence: 0, inputId: "evt-plan-1")
                .ConfigureAwait(false);
            ulong recoveredSeq = await coordB
                .AppendInputAsync(runId, def, new MachineInput("PLAN_READY"), expectedLastSubjectSequence: 0, inputId: "evt-plan-1")
                .ConfigureAwait(false);

            await Assert.That(recoveredSeq).IsEqualTo(firstSeq);

            // Race two leaderless coordinators from the same folded sequence.
            Task<(ulong Sequence, MachineState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)> raceA =
                coordA.StepAndAppendAsync(runId, def, new MachineInput("PLAN_APPROVED"), inputId: "evt-approve-a");
            Task<(ulong Sequence, MachineState State, IReadOnlyList<WorkItem> EffectWorkItems, bool WasRejected, string? RejectionReason)> raceB =
                coordB.StepAndAppendAsync(runId, def, new MachineInput("PLAN_APPROVED"), inputId: "evt-approve-b");

            var results = await Task.WhenAll(raceA, raceB).ConfigureAwait(false);
            int accepted = results.Count(static r => !r.WasRejected);
            int rejected = results.Count(static r => r.WasRejected);

            await Assert.That(accepted).IsEqualTo(1);
            await Assert.That(rejected).IsEqualTo(1);

            NatsStatechartSnapshotRecord? snapshot = await coordB.TryLoadSnapshotAsync(runId).ConfigureAwait(false);
            await Assert.That(snapshot).IsNotNull();
            await Assert.That(snapshot!.LastFoldedSequence).IsGreaterThanOrEqualTo(2UL);

            (MachineState folded, ulong lastSeq, _) = await coordB.FoldAsync(runId, def).ConfigureAwait(false);
            await Assert.That(folded.ActiveLeafIds.Contains("Implementing")).IsTrue();
            await Assert.That(lastSeq).IsEqualTo(snapshot.LastFoldedSequence);

            // Verify stale snapshot cannot overwrite a newer checkpoint.
            bool overwrote = await coordA.SaveSnapshotAsync(runId, 1UL, new StatechartEngine().CreateInitialState(def)).ConfigureAwait(false);
            await Assert.That(overwrote).IsFalse();
        }
    }

    [Test]
    public async Task NatsStatechartRunCoordinator_Emits_Deterministic_Deduped_Effect_WorkItems()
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
                NatsStatechartRunCoordinator coordinator = new(provisioner, subjects, serializer, workQueue: queue, timeProvider: clock);
                MachineDefinition def = BuildLinearFactoryDefinition();
                RunId runId = new($"run-fx-{Guid.NewGuid():N}"[..15]);

                var step = await coordinator
                    .StepAndAppendAsync(runId, def, new MachineInput("PLAN_READY"), inputId: "plan-ready")
                    .ConfigureAwait(false);

                await Assert.That(step.WasRejected).IsFalse();
                await Assert.That(step.EffectWorkItems.Count).IsEqualTo(2);

                string expected0 = $"fx-{runId.Value}-{step.Sequence}-0";
                string expected1 = $"fx-{runId.Value}-{step.Sequence}-1";
                await Assert.That(step.EffectWorkItems[0].IdempotencyKey).IsEqualTo(expected0);
                await Assert.That(step.EffectWorkItems[1].IdempotencyKey).IsEqualTo(expected1);
                await Assert.That(step.EffectWorkItems[0].PayloadType).IsEqualTo(AgentWorkItemExecutor.SpawnAgentPayloadType);
                await Assert.That(step.EffectWorkItems[1].PayloadType).IsEqualTo(AgentWorkItemExecutor.EvaluateGatePayloadType);

                // Re-enqueuing the exact deterministic effect items must deduplicate via JetStream Nats-Msg-Id.
                await queue.EnqueueAsync(step.EffectWorkItems[0]).ConfigureAwait(false);
                await queue.EnqueueAsync(step.EffectWorkItems[1]).ConfigureAwait(false);

                INatsJSStream fxStream = await provisioner.JetStream.GetStreamAsync(subjects.WorkQueueStream).ConfigureAwait(false);
                await Assert.That(fxStream.Info.State.Messages).IsEqualTo(2L);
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

        IReadOnlyList<NatsHumanGateRecord> replayedAfter =
            await gateHandler.ReplayLatestGatesAsync(runId).ConfigureAwait(false);
        await Assert.That(replayedAfter.Count).IsEqualTo(2);
        NatsHumanGateRecord resolvedReplayed = replayedAfter.Single(r => string.Equals(r.InteractionId, planId, StringComparison.Ordinal));
        await Assert.That(resolvedReplayed.Outcome).IsEqualTo("approved");
        await Assert.That(resolvedReplayed.TaskDagJson).IsEqualTo(dagJson);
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
        await Assert.That(finalState.SpentTurns).IsEqualTo(3);
        await Assert.That(finalState.HopCountBySession[child.Value]).IsEqualTo(0);
        await Assert.That(cancelledSubjects.Contains(subjects.RunCancelSubject(parent), StringComparer.Ordinal)).IsTrue();
        await Assert.That(cancelledSubjects.Contains(subjects.RunCancelSubject(child), StringComparer.Ordinal)).IsTrue();

        GovernanceDecision afterCancel = await hostB.TryReserveSpawnAsync(runId, parent, currentDepth: 0, requestedBudgetUsd: 0.1m).ConfigureAwait(false);
        await Assert.That(afterCancel.Allowed).IsFalse();
    }

    private static Task ReadFirstSubjectAsync(
        INatsSub<byte[]> sub,
        ConcurrentQueue<string> target,
        CancellationToken ct) =>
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
                NatsStatechartRunCoordinator coordinator = new(provisioner, subjects, serializer, workQueue: queue, timeProvider: clock);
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

                MachineDefinition def = BuildLinearFactoryDefinition();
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

    private static AgentWorkItemExecutor BuildFactoryExecutor(
        List<string> executed,
        IGovernanceLedger ledger,
        TimeProvider clock) =>
        new(
            onSpawnAgent: (lease, payload, _) => RecordAndSucceedAsync(executed, $"spawn:{payload.GetProperty("agentSlug"u8).GetString()}", lease),
            onEvaluateGate: (lease, payload, _) => RecordAndSucceedAsync(executed, $"gate:{payload.GetProperty("gateName"u8).GetString()}", lease),
            onParkForHuman: (lease, _, _) => RecordAndSucceedAsync(executed, "park", lease),
            onEscalate: (lease, _, _) => RecordAndSucceedAsync(executed, "escalate", lease),
            onCompleteRun: (lease, payload, _) => RecordAndSucceedAsync(executed, $"complete:{payload.GetProperty("outcome"u8).GetString()}", lease),
            onSubagentSpawn: (lease, _, _) => RecordAndSucceedAsync(executed, "subagent.spawn", lease),
            onSubagentFork: (lease, _, _) => RecordAndSucceedAsync(executed, "subagent.fork", lease),
            onWakeInbox: (lease, _, _) => RecordAndSucceedAsync(executed, "session.wake_inbox", lease),
            onResolveInteraction: (lease, payload, _) => RecordAndSucceedAsync(executed, $"resolve:{payload.GetProperty("outcome"u8).GetString()}", lease),
            governanceLedger: ledger,
            timeProvider: clock);

    private static Task<WorkResult> RecordAndSucceedAsync(List<string> executed, string label, WorkLease lease)
    {
        executed.Add(label);
        return Task.FromResult(new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true));
    }

    private static async Task DriveFactoryScenarioAsync(
        NatsStatechartRunCoordinator coordinator,
        NatsWorkQueue queue,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider clock,
        RunId runId,
        SessionId sessionId,
        MachineDefinition def)
    {
        _ = await coordinator.StepAndAppendAsync(runId, def, new MachineInput("PLAN_READY")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new MachineInput("PARK")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new MachineInput("RESUME")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new MachineInput("PLAN_APPROVED")).ConfigureAwait(false);
        _ = await coordinator.StepAndAppendAsync(runId, def, new MachineInput("DONE")).ConfigureAwait(false);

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
            .ResolveInteractionAsync(
                runId,
                sessionId,
                new InteractionResolution { InteractionId = "gate-e2e", Outcome = "approved" },
                resetHopCount: true)
            .ConfigureAwait(false);
    }

    private static async Task AssertFactoryOutcomesAsync(
        List<string> executed,
        NatsGovernanceLedger ledger,
        NatsStatechartRunCoordinator coordinator,
        RunId runId,
        SessionId sessionId,
        MachineDefinition def)
    {
        await Assert.That(executed).Contains("spawn:planner");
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

        (MachineState finalState, _, _) = await coordinator.FoldAsync(runId, def).ConfigureAwait(false);
        await Assert.That(finalState.IsCompleted).IsTrue();
        await Assert.That(finalState.ActiveLeafIds.Contains("Done")).IsTrue();
    }

    private static MachineDefinition BuildLinearFactoryDefinition() => new()
    {
        Id = "factory-issue-flow",
        Version = "1.0.0",
        InitialStateId = "Planning",
        States = new Dictionary<string, StateNode>(StringComparer.Ordinal)
        {
            ["Planning"] = new() { Id = "Planning", Kind = StateNodeKind.Atomic },
            ["PlanReview"] = new() { Id = "PlanReview", Kind = StateNodeKind.Atomic },
            ["Implementing"] = new() { Id = "Implementing", Kind = StateNodeKind.Atomic },
            ["Parked"] = new() { Id = "Parked", Kind = StateNodeKind.Atomic },
            ["Done"] = new() { Id = "Done", Kind = StateNodeKind.Final },
            ["Escalated"] = new() { Id = "Escalated", Kind = StateNodeKind.Final },
        },
        Transitions =
        [
            new()
            {
                EventName = "PLAN_READY",
                SourceStateId = "Planning",
                TargetStateId = "PlanReview",
                Effects =
                [
                    new SpawnAgentEffect("planner", "PlanReview", "Draft implementation plan"),
                    new EvaluateGateEffect("plan_gate", "PlanReview"),
                ],
            },
            new()
            {
                EventName = "PLAN_APPROVED",
                SourceStateId = "PlanReview",
                TargetStateId = "Implementing",
                Effects = [new SpawnAgentEffect("coder", "Implementing", "Implement approved plan")],
            },
            new()
            {
                EventName = "DONE",
                SourceStateId = "Implementing",
                TargetStateId = "Done",
                Effects = [new CompleteRunEffect("done", "Done")],
            },
        ],
    };
}
