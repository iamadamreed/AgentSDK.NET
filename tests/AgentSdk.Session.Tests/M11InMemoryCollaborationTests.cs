using System.Net;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;
using AgentSdk.Session.Collaboration;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class M11InMemoryCollaborationTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task WorkerMcpServer_Lists_Sorted_Pack1_And_Pack2_Tools_And_Calls_BroadcastStatus()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryCollaborationBusHandler collab = new(time);
        InMemorySubagentBusHandler subagents = new(timeProvider: time);
        WorkerMcpServer server = new(collaborationHandler: collab, subagentHandler: subagents, timeProvider: time);

        try
        {
            await server.StartAsync().ConfigureAwait(false);
            SessionId sessionId = new("sess-m11-mcp");
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = sessionId,
                RunId = new RunId("run-m11-mcp"),
                GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal)
                {
                    WorkerMcpServer.CollaborationPack,
                    WorkerMcpServer.SubagentsPack,
                },
            });

            using HttpClient client = new();
            await VerifySortedToolListAsync(client, binding.WorkerMcpUri).ConfigureAwait(false);
            await VerifyBroadcastStatusCallAsync(client, binding.WorkerMcpUri, collab, sessionId).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task InMemoryCollaborationBusHandler_Preserves_All_Fields_Urgency_And_Status()
    {
        FakeTimeProvider time = new(BaseTime);
        List<(SessionId Session, string Status, string Summary, int? ProgressPct)> observed = [];
        InMemoryCollaborationBusHandler handler = new(
            timeProvider: time,
            maxHops: 4,
            onStatusBroadcast: (sid, status, summary, pct, _) => observed.Add((sid, status, summary, pct)));

        SessionId sender = new("sess-alpha");
        SessionId recipient = new("sess-beta");

        CollaborationMessageResult normal1 = await handler
            .SendMessageAsync(sender, recipient.Value, "normal-1", urgent: false)
            .ConfigureAwait(false);
        CollaborationMessageResult urgent1 = await handler
            .SendMessageAsync(sender, recipient.Value, "urgent-1", urgent: true)
            .ConfigureAwait(false);
        CollaborationMessageResult normal2 = await handler
            .SendMessageAsync(sender, recipient.Value, "normal-2", urgent: false)
            .ConfigureAwait(false);

        await Assert.That(normal1.Status).IsEqualTo("delivered");
        await Assert.That(normal1.HopRemaining).IsEqualTo(3);
        await Assert.That(urgent1.HopRemaining).IsEqualTo(3);
        await Assert.That(normal2.HopRemaining).IsEqualTo(3);
        await Assert.That(handler.GetPendingWakeCount(recipient)).IsEqualTo(3);

        IReadOnlyList<(InboxMessageItem Message, bool Urgent)> peeked = handler.PeekInbox(recipient);
        await Assert.That(peeked.Count).IsEqualTo(3);
        await Assert.That(peeked[0].Urgent).IsTrue();
        await Assert.That(peeked[0].Message.Content).IsEqualTo("urgent-1");
        await Assert.That(peeked[1].Urgent).IsFalse();
        await Assert.That(peeked[2].Urgent).IsFalse();

        IReadOnlyList<InboxMessageItem> drained = await handler.ReadInboxAsync(recipient).ConfigureAwait(false);
        await Assert.That(drained.Select(static m => m.Content).ToArray())
            .IsEquivalentTo(["urgent-1", "normal-1", "normal-2"]);
        await Assert.That(drained[0].From).IsEqualTo("sess-alpha");
        await Assert.That(drained[0].HopCount).IsEqualTo(1);
        await Assert.That(drained[0].SentAtUtc).IsEqualTo(BaseTime);
        await Assert.That(handler.GetPendingWakeCount(recipient)).IsEqualTo(0);

        BroadcastStatusResult statusResult = await handler
            .BroadcastStatusAsync(sender, "running", "Compiling modules", 42)
            .ConfigureAwait(false);
        await Assert.That(statusResult.Status).IsEqualTo("running");
        await Assert.That(statusResult.PublishedAtUtc).IsEqualTo(BaseTime);
        await Assert.That(handler.TryGetLatestStatus(sender, out string st, out string sm, out int? pct, out DateTimeOffset ts)).IsTrue();
        await Assert.That(st).IsEqualTo("running");
        await Assert.That(sm).IsEqualTo("Compiling modules");
        await Assert.That(pct).IsEqualTo(42);
        await Assert.That(ts).IsEqualTo(BaseTime);
        await Assert.That(observed.Count).IsEqualTo(1);

        await Assert.That(async () => await handler.BroadcastStatusAsync(sender, "running", "Bad pct", 101).ConfigureAwait(false))
            .ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task InMemorySubagentBusHandler_Preserves_Spawn_And_Fork_Metadata()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemorySubagentBusHandler handler = new(timeProvider: time);
        SessionId parent = new("sess-parent");

        SpawnSubagentRequest spawnReq = new("reviewer", "Audit auth flow", ["DESIGN.md", "DIFF.patch"], Branch: "feat/auth");
        SpawnSubagentResult spawned = await handler.SpawnSubagentAsync(parent, spawnReq).ConfigureAwait(false);
        await Assert.That(handler.TryGetSpawnedChild(
            spawned.SessionId,
            out string? agent,
            out string? brief,
            out IReadOnlyList<string>? refs,
            out string? branch,
            out string? taskPrompt,
            out bool isFork)).IsTrue();
        await Assert.That(agent).IsEqualTo("reviewer");
        await Assert.That(brief).IsEqualTo("Audit auth flow");
        await Assert.That(refs).IsEquivalentTo(["DESIGN.md", "DIFF.patch"]);
        await Assert.That(branch).IsEqualTo("feat/auth");
        await Assert.That(taskPrompt).IsNull();
        await Assert.That(isFork).IsFalse();

        ForkSubagentResult forked = await handler.ForkSubagentAsync(parent, "exp/retry", "Test backoff curve").ConfigureAwait(false);
        await Assert.That(handler.TryGetSpawnedChild(
            forked.ChildSessionId,
            out _,
            out _,
            out _,
            out string? forkBranch,
            out string? forkPrompt,
            out bool forkFlag)).IsTrue();
        await Assert.That(forkBranch).IsEqualTo("exp/retry");
        await Assert.That(forkPrompt).IsEqualTo("Test backoff curve");
        await Assert.That(forkFlag).IsTrue();
    }

    [Test]
    public async Task InMemorySubagentBusHandler_All_And_Quorum_Barriers_Emit_Single_Wake_And_Never_Lose_Wake()
    {
        FakeTimeProvider time = new(BaseTime);
        List<(string GroupId, bool EarlyUnreachable)> wakes = [];
        int delegateYields = 0;

        InMemorySubagentBusHandler handler = new(
            awaitDelegate: (_, _, _) =>
            {
                delegateYields++;
                return Task.FromResult($"{WorkerMcpServer.YieldWaitPrefix} Waiting. End turn cleanly now.");
            },
            onBarrierTriggered: (_, groupId, _, early) => wakes.Add((groupId, early)),
            timeProvider: time);

        SessionId parent = new("sess-orch");
        ParallelSpawnResult allGroup = await handler.SpawnParallelAsync(
            parent,
            [
                new ParallelTaskSpec("coder-a", "Implement A", ["SPEC.md"], Fork: false),
                new ParallelTaskSpec("coder-b", "Implement B", ["PLAN.md"], Fork: true),
            ],
            joinPolicy: "all",
            quorum: null).ConfigureAwait(false);

        await Assert.That(allGroup.ChildIds.Count).IsEqualTo(2);
        await Assert.That(handler.TryGetSpawnedChild(allGroup.ChildIds[1], out _, out string? bBrief, out IReadOnlyList<string>? bRefs, out _, out string? bPrompt, out bool bFork)).IsTrue();
        await Assert.That(bFork).IsTrue();
        await Assert.That(bBrief).IsEqualTo("Implement B");
        await Assert.That(bPrompt).IsEqualTo("Implement B");
        await Assert.That(bRefs).IsEquivalentTo(["PLAN.md"]);

        string yieldResult = await handler.AwaitSubagentsAsync(parent, allGroup.ChildIds).ConfigureAwait(false);
        await Assert.That(yieldResult).Contains(WorkerMcpServer.YieldWaitPrefix);
        await Assert.That(delegateYields).IsEqualTo(1);

        await Assert.That(handler.CompleteChild(allGroup.ChildIds[0], succeeded: true)).IsFalse();
        await Assert.That(handler.CompleteChild(allGroup.ChildIds[1], succeeded: false)).IsTrue();
        await Assert.That(handler.CompleteChild(allGroup.ChildIds[1], succeeded: true)).IsFalse();
        await Assert.That(wakes.Count).IsEqualTo(1);
        await Assert.That(wakes[0].EarlyUnreachable).IsFalse();

        // Calling AwaitSubagentsAsync after completion returns immediately without yielding (never-lost wake).
        string postComplete = await handler.AwaitSubagentsAsync(parent, allGroup.ChildIds).ConfigureAwait(false);
        await Assert.That(postComplete).DoesNotContain(WorkerMcpServer.YieldWaitPrefix);
        await Assert.That(delegateYields).IsEqualTo(1);

        await VerifyQuorumUnreachableEarlyWakeAsync(handler, parent, wakes).ConfigureAwait(false);
    }

    private static async Task VerifyQuorumUnreachableEarlyWakeAsync(
        InMemorySubagentBusHandler handler,
        SessionId parent,
        List<(string GroupId, bool EarlyUnreachable)> wakes)
    {
        ParallelSpawnResult quorumGroup = await handler.SpawnParallelAsync(
            parent,
            [
                new ParallelTaskSpec("w-1", "Task 1"),
                new ParallelTaskSpec("w-2", "Task 2"),
                new ParallelTaskSpec("w-3", "Task 3"),
            ],
            joinPolicy: "quorum",
            quorum: 2).ConfigureAwait(false);

        await Assert.That(handler.CompleteChild(quorumGroup.ChildIds[0], succeeded: false)).IsFalse();
        await Assert.That(handler.CompleteChild(quorumGroup.ChildIds[1], succeeded: false)).IsTrue();
        await Assert.That(handler.CompleteChild(quorumGroup.ChildIds[2], succeeded: true)).IsFalse();

        await Assert.That(wakes.Count).IsEqualTo(2);
        await Assert.That(wakes[1].GroupId).IsEqualTo(quorumGroup.GroupId);
        await Assert.That(wakes[1].EarlyUnreachable).IsTrue();

        await Assert.That(handler.TryGetBarrierSnapshot(
            quorumGroup.GroupId,
            out string policy,
            out int req,
            out int total,
            out int ok,
            out int fail,
            out bool wakeEmitted,
            out bool early)).IsTrue();
        await Assert.That(policy).IsEqualTo("quorum");
        await Assert.That(req).IsEqualTo(2);
        await Assert.That(total).IsEqualTo(3);
        await Assert.That(ok).IsEqualTo(1);
        await Assert.That(fail).IsEqualTo(2);
        await Assert.That(wakeEmitted).IsTrue();
        await Assert.That(early).IsTrue();
    }

    private static async Task VerifySortedToolListAsync(HttpClient client, Uri uri)
    {
        string body = await PostRpcAsync(client, uri, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""").ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(body);
        List<string> names = [.. doc.RootElement
            .GetProperty("result")
            .GetProperty("tools")
            .EnumerateArray()
            .Select(static t => t.GetProperty("name").GetString()!)];

        List<string> expected =
        [
            "await_subagents",
            "broadcast_status",
            "fork_subagent",
            "read_inbox",
            "send_message",
            "spawn_parallel",
            "spawn_subagent",
        ];

        await Assert.That(names).IsEquivalentTo(expected);
        List<string> sorted = [.. names.OrderBy(static n => n, StringComparer.Ordinal)];
        await Assert.That(names.SequenceEqual(sorted, StringComparer.Ordinal)).IsTrue();
    }

    private static async Task VerifyBroadcastStatusCallAsync(
        HttpClient client,
        Uri uri,
        InMemoryCollaborationBusHandler collab,
        SessionId sessionId)
    {
        string payload =
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"broadcast_status","arguments":{"status":"working","summary":"Reviewing PR","progressPct":75}}}""";
        string body = await PostRpcAsync(client, uri, payload).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement result = doc.RootElement.GetProperty("result");
        await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();

        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        using JsonDocument resultDoc = JsonDocument.Parse(text);
        await Assert.That(resultDoc.RootElement.GetProperty("status").GetString()).IsEqualTo("working");

        await Assert.That(collab.TryGetLatestStatus(sessionId, out string st, out string sm, out int? pct, out _)).IsTrue();
        await Assert.That(st).IsEqualTo("working");
        await Assert.That(sm).IsEqualTo("Reviewing PR");
        await Assert.That(pct).IsEqualTo(75);

        string badPayload =
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"broadcast_status","arguments":{"status":"working","summary":"Invalid","progressPct":150}}}""";
        string badBody = await PostRpcAsync(client, uri, badPayload).ConfigureAwait(false);
        using JsonDocument badDoc = JsonDocument.Parse(badBody);
        await Assert.That(badDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean()).IsTrue();
    }

    private static async Task<string> PostRpcAsync(HttpClient client, Uri uri, string json)
    {
        using StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(uri, content).ConfigureAwait(false);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }
}
