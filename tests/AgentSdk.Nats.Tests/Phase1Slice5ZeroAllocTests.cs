using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Mcp;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Telemetry;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using AgentSdk.WorkQueue.Payloads;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class Phase1Slice5ZeroAllocTests
{
    [Test]
    public async Task NatsJsonContext_Has_Zero_Global_Converters_And_RoundTrips_ThrottledAccounts()
    {
        await Assert.That(NatsJsonContext.Default.Options.Converters.Count).IsEqualTo(0);

        WorkerCapabilityAdvertisement empty = new()
        {
            WorkerId = new WorkerId("w-0"),
            HeartbeatExpiresAtUtc = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero),
            ThrottledAccounts = FrozenSet<AccountId>.Empty,
        };
        string emptyJson = JsonSerializer.Serialize(empty, NatsJsonContext.Default.WorkerCapabilityAdvertisement);
        await Assert.That(emptyJson).Contains("\"throttledAccounts\":[]");
        WorkerCapabilityAdvertisement emptyBack = JsonSerializer.Deserialize(
            emptyJson, NatsJsonContext.Default.WorkerCapabilityAdvertisement)!;
        await Assert.That(emptyBack.ThrottledAccounts.Count).IsEqualTo(0);

        WorkerCapabilityAdvertisement single = empty with
        {
            ThrottledAccounts = new HashSet<AccountId> { new("only") },
        };
        string singleJson = JsonSerializer.Serialize(single, NatsJsonContext.Default.WorkerCapabilityAdvertisement);
        await Assert.That(singleJson).Contains("\"throttledAccounts\":[\"only\"]");

        WorkerCapabilityAdvertisement pair = empty with
        {
            ThrottledAccounts = new HashSet<AccountId> { new("zeta"), new("alpha") },
        };
        string pairJson = JsonSerializer.Serialize(pair, NatsJsonContext.Default.WorkerCapabilityAdvertisement);
        await Assert.That(pairJson).Contains("\"throttledAccounts\":[\"alpha\",\"zeta\"]");

        WorkerCapabilityAdvertisement many = empty with
        {
            ThrottledAccounts = new HashSet<AccountId> { new("e"), new("b"), new("d"), new("a"), new("c") },
        };
        string manyJson = JsonSerializer.Serialize(many, NatsJsonContext.Default.WorkerCapabilityAdvertisement);
        await Assert.That(manyJson).Contains("\"throttledAccounts\":[\"a\",\"b\",\"c\",\"d\",\"e\"]");
        WorkerCapabilityAdvertisement manyBack = JsonSerializer.Deserialize(
            manyJson, NatsJsonContext.Default.WorkerCapabilityAdvertisement)!;
        await Assert.That(manyBack.ThrottledAccounts).IsEquivalentTo(many.ThrottledAccounts);
    }

    [Test]
    public async Task GovernanceAuthToken_RoundTrips_And_Preserves_Exact_Failure_Reasons()
    {
        byte[] key = [.. Enumerable.Range(1, 32).Select(static i => (byte)i)];
        RunId runId = new("run-123");
        SessionId sessionId = new("sid-456");
        DateTimeOffset now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset expires = now.AddMinutes(5);

        await Assert.That(GovernanceAuthToken.DefaultAuthorizedIssuers is FrozenSet<string>).IsTrue();

        GovernanceAuthToken valid = GovernanceAuthToken.Issue(runId, sessionId, GovernanceAuthToken.HumanIssuer, expires, key);
        await Assert.That(valid.TryVerify(runId, sessionId, key, now, out string? okReason)).IsTrue();
        await Assert.That(okReason).IsNull();

        await Assert.That(valid.TryVerify(runId, sessionId, "short"u8, now, out string? shortKeyReason)).IsFalse();
        await Assert.That(shortKeyReason).IsEqualTo("Signing key is missing or shorter than the minimum required length.");

        GovernanceAuthToken emptyIssuer = valid with { Issuer = "  " };
        await Assert.That(emptyIssuer.TryVerify(runId, sessionId, key, now, out string? emptyIssuerReason)).IsFalse();
        await Assert.That(emptyIssuerReason).IsEqualTo("Governance auth token issuer or signature is empty.");

        GovernanceAuthToken badIssuer = GovernanceAuthToken.Issue(runId, sessionId, "rogue", expires, key);
        await Assert.That(badIssuer.TryVerify(runId, sessionId, key, now, out string? badIssuerReason)).IsFalse();
        await Assert.That(badIssuerReason).IsEqualTo("Governance auth token issuer 'rogue' is not authorized.");

        await Assert.That(valid.TryVerify(new RunId("other-run"), sessionId, key, now, out string? runMismatch)).IsFalse();
        await Assert.That(runMismatch).IsEqualTo("Governance auth token root run 'run-123' does not match expected 'other-run'.");

        await Assert.That(valid.TryVerify(runId, new SessionId("other-sid"), key, now, out string? sidMismatch)).IsFalse();
        await Assert.That(sidMismatch).IsEqualTo("Governance auth token session 'sid-456' does not match expected 'other-sid'.");

        await Assert.That(valid.TryVerify(runId, sessionId, key, expires.AddTicks(1), out string? expiredReason)).IsFalse();
        await Assert.That(expiredReason).IsEqualTo("Governance auth token has expired.");

        GovernanceAuthToken invalidBase64 = valid with { Signature = "!!!not-base64url!!!" };
        await Assert.That(invalidBase64.TryVerify(runId, sessionId, key, now, out string? invalidEncodingReason)).IsFalse();
        await Assert.That(invalidEncodingReason).IsEqualTo("Governance auth token signature encoding is invalid.");

        GovernanceAuthToken shortValidBase64 = valid with { Signature = "AAAA" };
        await Assert.That(shortValidBase64.TryVerify(runId, sessionId, key, now, out string? shortSigReason)).IsFalse();
        await Assert.That(shortSigReason).IsEqualTo("Governance auth token signature verification failed.");

        GovernanceAuthToken tamperedLong = valid with { Signature = valid.Signature + "AAAA" };
        await Assert.That(tamperedLong.TryVerify(runId, sessionId, key, now, out string? longSigReason)).IsFalse();
        await Assert.That(longSigReason).IsEqualTo("Governance auth token signature verification failed.");

        byte[] wrongKey = [.. Enumerable.Range(33, 32).Select(static i => (byte)i)];
        await Assert.That(valid.TryVerify(runId, sessionId, wrongKey, now, out string? wrongKeyReason)).IsFalse();
        await Assert.That(wrongKeyReason).IsEqualTo("Governance auth token signature verification failed.");

        // Long issuer exercises ArrayPool fallback (> 512 UTF-8 bytes)
        string longIssuer = new('i', 520);
        HashSet<string> allowedLong = new(StringComparer.Ordinal) { longIssuer };
        GovernanceAuthToken longValid = GovernanceAuthToken.Issue(runId, sessionId, longIssuer, expires, key);
        await Assert.That(longValid.TryVerify(runId, sessionId, key, now, out string? longOkReason, allowedLong)).IsTrue();
        await Assert.That(longOkReason).IsNull();
    }

    [Test]
    public async Task SubjectRegistry_SanitizeToken_Returns_Same_Instance_When_Clean_And_Replaces_When_Dirty()
    {
        const string clean = "Worker_01-prodAZ";
        string cleanResult = SubjectRegistry.SanitizeToken(clean);
        await Assert.That(ReferenceEquals(clean, cleanResult)).IsTrue();

        string dirtyResult = SubjectRegistry.SanitizeToken("a.b/c:d*e>f g");
        await Assert.That(dirtyResult).IsEqualTo("a_b_c_d_e_f_g");

        SubjectRegistry registry = new("ag", "AG");
        await Assert.That(registry.EventsStream).IsEqualTo("AG_EVENTS");
        await Assert.That(ReferenceEquals(registry.EventsAllWildcard(), registry.EventsAllWildcard())).IsTrue();
        await Assert.That(ReferenceEquals(registry.SessionCreateSubject(), registry.SessionCreateSubject())).IsTrue();
        await Assert.That(ReferenceEquals(registry.MaxDeliveriesAdvisorySubject(), registry.MaxDeliveriesAdvisorySubject())).IsTrue();
    }

    [Test]
    public async Task NatsTracePropagator_Handles_Empty_Single_And_Multi_Baggage()
    {
        NatsHeaders emptyHeaders = new();
        IReadOnlyDictionary<string, string> emptyBaggage = NatsTracePropagator.ExtractBaggage(emptyHeaders);
        await Assert.That(ReferenceEquals(emptyBaggage, FrozenDictionary<string, string>.Empty)).IsTrue();

        using Activity singleActivity = new("single-op");
        singleActivity.AddBaggage("tenant", "acme");
        NatsHeaders singleHeaders = new();
        NatsTracePropagator.Inject(singleActivity, singleHeaders);
        await Assert.That(singleHeaders["baggage"].ToString()).IsEqualTo("tenant=acme");

        IReadOnlyDictionary<string, string> singleExtracted = NatsTracePropagator.ExtractBaggage(singleHeaders);
        await Assert.That(singleExtracted.Count).IsEqualTo(1);
        await Assert.That(singleExtracted["tenant"]).IsEqualTo("acme");

        using Activity multiActivity = new("multi-op");
        // Activity.Baggage enumerates in LIFO order, so the first-seen (most recently added) entry wins.
        multiActivity.AddBaggage("tenant", "older-duplicate");
        multiActivity.AddBaggage("env", "staging");
        multiActivity.AddBaggage("tenant", "acme corp");
        NatsHeaders multiHeaders = new();
        NatsTracePropagator.Inject(multiActivity, multiHeaders);

        IReadOnlyDictionary<string, string> multiExtracted = NatsTracePropagator.ExtractBaggage(multiHeaders);
        await Assert.That(multiExtracted.Count).IsEqualTo(2);
        await Assert.That(multiExtracted["tenant"]).IsEqualTo("acme corp");
        await Assert.That(multiExtracted["env"]).IsEqualTo("staging");

        NatsHeaders propsHeaders = new() { ["baggage"] = "k1=v1;prop=foo, k2=hello%20world;bar=baz" };
        IReadOnlyDictionary<string, string> propsExtracted = NatsTracePropagator.ExtractBaggage(propsHeaders);
        await Assert.That(propsExtracted["k1"]).IsEqualTo("v1");
        await Assert.That(propsExtracted["k2"]).IsEqualTo("hello world");
    }

    [Test]
    public async Task NatsLenientAgentEventSerializer_Skips_Nested_Values_In_Single_Pass()
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        byte[] payload = """
            {
              "nested": {
                "sessionId": "WRONG-NESTED",
                "sequence": 99999,
                "deep": [1, 2, { "eventId": "WRONG-DEEP" }]
              },
              "$type": "future_event_v2",
              "SESSIONID": "sid-real",
              "Sequence": 42,
              "journalEpoch": "epoch-1",
              "workerEpoch": 3,
              "agentEpoch": 7,
              "sourceLine": 19,
              "sourceTimestampUtc": "2026-12-27T12:00:00+00:00",
              "publishedAtUtc": "2026-12-27T12:00:01+00:00",
              "eventId": "evt-real",
              "extraArray": ["a", "b", { "publishedAtUtc": "2099-01-01T00:00:00Z" }]
            }
            """u8.ToArray();

        AgentEvent decoded = serializer.Deserialize<AgentEvent>(payload);
        await Assert.That(decoded is UnknownAgentEvent).IsTrue();
        UnknownAgentEvent unknown = (UnknownAgentEvent)decoded;
        await Assert.That(unknown.RawDiscriminator).IsEqualTo("future_event_v2");
        await Assert.That(unknown.SessionId).IsEqualTo(new SessionId("sid-real"));
        await Assert.That(unknown.Sequence).IsEqualTo(42UL);
        await Assert.That(unknown.JournalEpoch).IsEqualTo("epoch-1");
        await Assert.That(unknown.WorkerEpoch).IsEqualTo(3UL);
        await Assert.That(unknown.AgentEpoch).IsEqualTo(7UL);
        await Assert.That(unknown.SourceLine).IsEqualTo(19UL);
        await Assert.That(unknown.EventId).IsEqualTo("evt-real");
        await Assert.That(unknown.SourceTimestampUtc).IsEqualTo(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        await Assert.That(unknown.PublishedAtUtc).IsEqualTo(new DateTimeOffset(2026, 12, 27, 12, 0, 1, TimeSpan.Zero));

        // Verify IBufferWriter<byte> forwarding
        ArrayBufferWriter<byte> buffer = new();
        serializer.Serialize(new NatsRpcError("ERR", "boom"), buffer);
        NatsRpcError errorBack = serializer.Deserialize<NatsRpcError>(buffer.WrittenSpan);
        await Assert.That(errorBack.Code).IsEqualTo("ERR");
        await Assert.That(errorBack.Message).IsEqualTo("boom");
    }

    [Test]
    public async Task AgentNatsSerializer_Caches_And_Supports_MultiSegment_ReadOnlySequence()
    {
        IAgentSerializer baseSerializer = NatsSerializerFactory.CreateDefault();
        AgentNatsSerializer<NatsRpcError> s1 = AgentNatsSerializer<NatsRpcError>.GetOrCreate(baseSerializer);
        AgentNatsSerializer<NatsRpcError> s2 = AgentNatsSerializer<NatsRpcError>.GetOrCreate(baseSerializer);
        await Assert.That(ReferenceEquals(s1, s2)).IsTrue();

        NatsRpcError original = new("TEST_CODE", "hello multi-segment world");
        ArrayBufferWriter<byte> writer = new();
        s1.Serialize(writer, original);

        ReadOnlySequence<byte> single = new(writer.WrittenMemory);
        await Assert.That(s1.Deserialize(in single)).IsEqualTo(original);

        byte[] full = writer.WrittenSpan.ToArray();
        int split = full.Length / 2;
        BufferSegment first = new(full.AsMemory(0, split));
        BufferSegment last = first.Append(full.AsMemory(split));
        ReadOnlySequence<byte> multi = new(first, 0, last, last.Memory.Length);
        await Assert.That(s1.Deserialize(in multi)).IsEqualTo(original);
    }

    [Test]
    public async Task WorkItemPayloadSerializer_Utf8Span_Overloads_RoundTrip()
    {
        SpawnAgentWorkPayload spawn = new("run-u", 7, 2, "coder", "n7", "Do it", "spawn");
        byte[] utf8 = Encoding.UTF8.GetBytes(WorkItemPayloadSerializer.Serialize(spawn));
        await Assert.That(WorkItemPayloadSerializer.DeserializeSpawnAgent(utf8)).IsEqualTo(spawn);
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeSpawnAgent("null"u8)).Throws<JsonException>();

        WakeInboxWorkPayload wake = new(99, "sid-u", "msg-u", Urgent: true);
        byte[] wakeUtf8 = Encoding.UTF8.GetBytes(WorkItemPayloadSerializer.Serialize(wake));
        await Assert.That(WorkItemPayloadSerializer.DeserializeWakeInbox(wakeUtf8)).IsEqualTo(wake);
    }

    [Test]
    public async Task NatsMcpStreamChunkHeaders_ToolSet_Covers_Zero_One_Two_And_Many()
    {
        await Assert.That(NatsMcpStreamChunkHeaders.SerializeToolSet(FrozenSet<string>.Empty)).IsEqualTo("[]");
        await Assert.That(NatsMcpStreamChunkHeaders.SerializeToolSet(new HashSet<string>(StringComparer.Ordinal) { "only" })).IsEqualTo("""["only"]""");
        await Assert.That(NatsMcpStreamChunkHeaders.SerializeToolSet(new HashSet<string>(StringComparer.Ordinal) { "b", "a" })).IsEqualTo("""["a","b"]""");
        string? manyJson = NatsMcpStreamChunkHeaders.SerializeToolSet(new HashSet<string>(StringComparer.Ordinal) { "d", "b", "c", "a" });
        await Assert.That(manyJson).IsEqualTo("""["a","b","c","d"]""");
        IReadOnlySet<string>? parsed = NatsMcpStreamChunkHeaders.DeserializeToolSet(manyJson);
        await Assert.That(parsed!).IsEquivalentTo(["a", "b", "c", "d"]);
    }

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        public BufferSegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public BufferSegment Append(ReadOnlyMemory<byte> memory)
        {
            BufferSegment next = new(memory)
            {
                RunningIndex = RunningIndex + Memory.Length,
            };
            Next = next;
            return next;
        }
    }
}
