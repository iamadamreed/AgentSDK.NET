using AgentSdk.Abstractions.Identifiers;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class BehaviorTreeParkAndWorkQueueChaosTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Park_And_Resume_Preserves_Exact_Active_Cursor_Set_Across_Parallel_Branches()
    {
        BehaviorTreeDefinition definition = Bt.Tree(
            "park-resume-parallel",
            Bt.Select(
                id: "root",
                children:
                [
                    Bt.When("RESUME", FlowDirective.Resume),
                    Bt.When("PARK", FlowDirective.Park, reason: "human pause"),
                    Bt.Parallel(
                        join: ParallelJoinMode.All,
                        id: "par",
                        children:
                        [
                            Bt.Agent("reviewer", id: "review", doneCue: "review.ok", failCue: "review.fail"),
                            Bt.Agent("security", id: "security", doneCue: "security.ok", failCue: "security.fail"),
                        ]),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(definition, initialBudgetUsd: 5.0m);
        BehaviorStepResult<BehaviorState> halfDone = engine.Step(definition, state, new BehaviorInput("review.ok"));
        await Assert.That(halfDone.NextState.ActiveLeaves.Count).IsEqualTo(1);
        await Assert.That(halfDone.NextState.ActiveLeaves[0].LeafId).IsEqualTo("security");

        BehaviorStepResult<BehaviorState> parked = engine.Step(definition, halfDone.NextState, new BehaviorInput("PARK"));
        await Assert.That(parked.WasRejected).IsFalse();
        await Assert.That(parked.NextState.IsParked).IsTrue();
        await Assert.That(parked.NextState.ParkedLeaves.Count).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> resumed = engine.Step(definition, parked.NextState, new BehaviorInput("RESUME"));
        await Assert.That(resumed.WasRejected).IsFalse();
        await Assert.That(resumed.NextState.IsParked).IsFalse();
        await Assert.That(resumed.NextState.ActiveLeaves[0].LeafId).IsEqualTo("security");

        BehaviorStepResult<BehaviorState> completed = engine.Step(definition, resumed.NextState, new BehaviorInput("security.ok"));
        await Assert.That(completed.NextState.IsCompleted).IsTrue();
    }

    [Test]
    public async Task Seeded_InMemoryWorkQueue_Chaos_Enforces_AtMostOneActiveLease_And_DeadLetters_Exhausted_Items()
    {
        Random rng = new(9001);
        FakeTimeProvider time = new(BaseTime);
        List<DeadLetterAdvisory> deadLetters = [];
        InMemoryWorkQueue queue = new(time, dlq => deadLetters.Add(dlq));

        HashSet<string> allIds = await EnqueueChaosItemsAsync(queue, count: 12).ConfigureAwait(false);
        HashSet<string> ackedIds = await RunChaosLoopAsync(rng, queue, time, steps: 80).ConfigureAwait(false);
        await DrainQueueAsync(queue, time, ackedIds).ConfigureAwait(false);

        HashSet<string> deadIds = new(deadLetters.Select(static d => d.Item.Id), StringComparer.Ordinal);
        await Assert.That(ackedIds.Overlaps(deadIds)).IsFalse();
        HashSet<string> accounted = new(ackedIds, StringComparer.Ordinal);
        accounted.UnionWith(deadIds);
        await Assert.That(accounted.SetEquals(allIds)).IsTrue();
    }

    private static async Task<HashSet<string>> EnqueueChaosItemsAsync(InMemoryWorkQueue queue, int count)
    {
        WorkPriorityLane[] lanes =
        [
            WorkPriorityLane.P0Interactive,
            WorkPriorityLane.P1InFlightAndWarmForks,
            WorkPriorityLane.P2BatchFactory,
        ];

        HashSet<string> allIds = new(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string id = $"item-{i}";
            allIds.Add(id);
            await queue.EnqueueAsync(new WorkItem
            {
                Id = id,
                IdempotencyKey = $"idem-{id}",
                RootRunId = new RunId("run-chaos"),
                Lane = lanes[i % lanes.Length],
                RequiredProvider = AgentProviderId.Claude,
                PayloadType = "chaos",
                PayloadJson = "{}",
                AckWait = TimeSpan.FromSeconds(30),
                MaxDeliver = 2,
            }).ConfigureAwait(false);
        }

        return allIds;
    }

    private static async Task<HashSet<string>> RunChaosLoopAsync(
        Random rng,
        InMemoryWorkQueue queue,
        FakeTimeProvider time,
        int steps)
    {
        WorkerId workerA = new("worker-a");
        WorkerId workerB = new("worker-b");
        List<WorkLease> activeLeases = [];
        HashSet<string> ackedIds = new(StringComparer.Ordinal);

        for (int step = 0; step < steps; step++)
        {
            int action = rng.Next(0, 5);
            if (action == 0)
            {
                WorkLease? lease = await queue.TryDequeueAsync(MakeWorker(step % 2 == 0 ? workerA : workerB, time)).ConfigureAwait(false);
                if (lease is not null)
                {
                    await Assert.That(activeLeases.Any(l => string.Equals(l.Item.Id, lease.Item.Id, StringComparison.Ordinal))).IsFalse();
                    activeLeases.Add(lease);
                }
            }
            else if (action == 1 && activeLeases.Count > 0)
            {
                WorkLease lease = PopRandom(rng, activeLeases);
                if (await queue.AckAsync(lease.LeaseId, MakeResult(lease, "done", time)).ConfigureAwait(false))
                {
                    ackedIds.Add(lease.Item.Id);
                    await Assert.That(await queue.TryGetMemoizedResultAsync(lease.Item.IdempotencyKey).ConfigureAwait(false)).IsNotNull();
                }
            }
            else if (action == 2 && activeLeases.Count > 0)
            {
                WorkLease lease = activeLeases[rng.Next(activeLeases.Count)];
                await queue.AckProgressAsync(lease.LeaseId, TimeSpan.FromSeconds(45)).ConfigureAwait(false);
            }
            else if (action == 3 && activeLeases.Count > 0)
            {
                WorkLease lease = PopRandom(rng, activeLeases);
                await queue.NackAsync(lease.LeaseId, "transient-failure").ConfigureAwait(false);
            }
            else
            {
                time.Advance(TimeSpan.FromSeconds(35));
                activeLeases.RemoveAll(l => l.ExpiresAtUtc <= time.GetUtcNow());
            }
        }

        return ackedIds;
    }

    private static async Task DrainQueueAsync(InMemoryWorkQueue queue, FakeTimeProvider time, HashSet<string> ackedIds)
    {
        WorkerId worker = new("worker-a");
        for (int drain = 0; drain < 40; drain++)
        {
            time.Advance(TimeSpan.FromSeconds(35));
            WorkLease? lease = await queue.TryDequeueAsync(MakeWorker(worker, time)).ConfigureAwait(false);
            if (lease is null)
            {
                break;
            }

            if (await queue.AckAsync(lease.LeaseId, MakeResult(lease, "drained", time)).ConfigureAwait(false))
            {
                ackedIds.Add(lease.Item.Id);
            }
        }
    }

    private static WorkLease PopRandom(Random rng, List<WorkLease> list)
    {
        int idx = rng.Next(list.Count);
        WorkLease item = list[idx];
        list.RemoveAt(idx);
        return item;
    }

    private static WorkerCapabilityAdvertisement MakeWorker(WorkerId id, FakeTimeProvider time) => new()
    {
        WorkerId = id,
        SupportedProviders = [AgentProviderId.Claude],
        ActiveSlots = 0,
        MaxConcurrency = 4,
        HeartbeatExpiresAtUtc = time.GetUtcNow().AddMinutes(10),
    };

    private static WorkResult MakeResult(WorkLease lease, string output, FakeTimeProvider time) => new(
        lease.Item.Id,
        lease.Item.IdempotencyKey,
        Succeeded: true,
        OutputJson: output,
        ErrorMessage: null,
        CompletedAtUtc: time.GetUtcNow());
}
