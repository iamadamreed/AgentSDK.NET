using AgentSdk.Abstractions.Identifiers;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class StatechartHistoryAndWorkQueueChaosTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Shallow_And_Deep_History_Transitions_Restore_Exact_Target_States()
    {
        MachineDefinition definition = new MachineBuilder("history-test", "1.0.0")
            .WithInitialState("Active")
            .AddCompound("Active", initialChildId: "Phase1")
            .AddCompound("Phase1", initialChildId: "StepA", parentId: "Active")
            .AddAtomic("StepA", parentId: "Phase1")
            .AddAtomic("StepB", parentId: "Phase1")
            .AddAtomic("Phase2", parentId: "Active")
            .AddShallowHistory("ShallowHist", parentId: "Active", defaultTargetId: "Phase1")
            .AddDeepHistory("DeepHist", parentId: "Active", defaultTargetId: "Phase1")
            .AddAtomic("Paused")
            .AddTransition("StepA", "next", "StepB")
            .AddTransition("Active", "pause", "Paused")
            .AddTransition("Paused", "resume.shallow", "ShallowHist")
            .AddTransition("Paused", "resume.deep", "DeepHist")
            .Build();

        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(definition, initialBudgetUsd: 5.0m);
        state = engine.Step(definition, state, new MachineInput("next")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("StepB");

        state = engine.Step(definition, state, new MachineInput("pause")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("Paused");

        MachineTransitionResult deepResumed = engine.Step(definition, state, new MachineInput("resume.deep"));
        await Assert.That(deepResumed.WasRejected).IsFalse();
        await Assert.That(deepResumed.NextState.ActiveLeafIds).Contains("StepB");

        MachineState pausedAgain = engine.Step(definition, deepResumed.NextState, new MachineInput("pause")).NextState;
        MachineTransitionResult shallowResumed = engine.Step(definition, pausedAgain, new MachineInput("resume.shallow"));
        await Assert.That(shallowResumed.WasRejected).IsFalse();
        await Assert.That(shallowResumed.NextState.ActiveLeafIds).Contains("StepA");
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
