using System.Diagnostics;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Telemetry;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsTracePropagationTests
{
    [Test]
    public async Task Inject_And_Extract_RoundTrips_W3C_TraceParent_TraceState_And_Baggage()
    {
        using ActivityListener listener = CreateAgentSdkListener(out List<Activity> recorded);
        ActivitySource.AddActivityListener(listener);

        using Activity? parent = AgentSdkDiagnostics.ActivitySource.StartActivity("test.producer", ActivityKind.Producer);
        await Assert.That(parent).IsNotNull();
        parent!.TraceStateString = "sdk=agentsdk,env=test";
        parent.AddBaggage("tenant.id", "acme corp");
        parent.AddBaggage("run.tag", "alpha/1");

        NatsHeaders headers = new();
        NatsTracePropagator.Inject(parent, headers);

        await Assert.That(headers.TryGetLastValue(NatsTracePropagator.TraceParentHeader, out string? traceParent)).IsTrue();
        await Assert.That(traceParent).IsNotNull();
        await Assert.That(headers.TryGetLastValue(NatsTracePropagator.TraceStateHeader, out string? traceState)).IsTrue();
        await Assert.That(traceState).IsEqualTo("sdk=agentsdk,env=test");

        IReadOnlyDictionary<string, string> baggage = NatsTracePropagator.ExtractBaggage(headers);
        await Assert.That(baggage["tenant.id"]).IsEqualTo("acme corp");
        await Assert.That(baggage["run.tag"]).IsEqualTo("alpha/1");

        using (Activity? consumer = NatsTracePropagator.StartConsumerActivity("test.consumer", headers))
        {
            await Assert.That(consumer).IsNotNull();
            await Assert.That(consumer!.TraceId).IsEqualTo(parent.TraceId);
            await Assert.That(consumer.ParentSpanId).IsEqualTo(parent.SpanId);
            await Assert.That(consumer.TraceStateString).IsEqualTo("sdk=agentsdk,env=test");
            await Assert.That(consumer.GetBaggageItem("tenant.id")).IsEqualTo("acme corp");
            await Assert.That(consumer.GetBaggageItem("run.tag")).IsEqualTo("alpha/1");
        }

        parent.Stop();
        await Assert.That(recorded.Count).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task Trace_Context_And_Baggage_Propagate_EndToEnd_Through_NatsWorkQueue()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer);
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, serializer, options: options);
            await using (queue.ConfigureAwait(false))
            {
                await VerifyWorkQueueTracePropagationAsync(queue).ConfigureAwait(false);
            }
        }
    }

    private static async Task VerifyWorkQueueTracePropagationAsync(NatsWorkQueue queue)
    {
        List<Activity> captured = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, AgentSdkDiagnostics.InstrumentationName, StringComparison.Ordinal)
                || source.Name.StartsWith("NATS", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a =>
            {
                lock (captured)
                {
                    captured.Add(a);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        WorkerCapabilityAdvertisement worker = new()
        {
            WorkerId = new WorkerId("w-trace"),
            SupportedProviders = [AgentProviderId.Claude],
            MaxConcurrency = 2,
            HeartbeatExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        await queue.RegisterWorkerAsync(worker).ConfigureAwait(false);

        (ActivityTraceId expectedTraceId, ActivitySpanId expectedParentSpanId) =
            await EnqueueWithProducerSpanAsync(queue).ConfigureAwait(false);

        WorkLease? lease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();
        await queue.AckAsync(lease!.LeaseId, new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true)).ConfigureAwait(false);

        List<Activity> snapshot;
        Activity? consumer;
        lock (captured)
        {
            snapshot = [.. captured];
            consumer = snapshot.FirstOrDefault(a =>
                string.Equals(a.OperationName, "agentsdk.workqueue.process", StringComparison.Ordinal)
                && a.TraceId == expectedTraceId);
        }

        await Assert.That(consumer).IsNotNull();
        await Assert.That(HasAncestorSpan(snapshot, consumer!, expectedParentSpanId)).IsTrue();
        await Assert.That(consumer!.GetBaggageItem("trace.key")).IsEqualTo("propagated-value");
    }

    private static bool HasAncestorSpan(
        IReadOnlyList<Activity> spans,
        Activity consumer,
        ActivitySpanId expectedAncestor)
    {
        ActivitySpanId currentParent = consumer.ParentSpanId;
        for (int hop = 0; hop < 4 && currentParent != default; hop++)
        {
            if (currentParent == expectedAncestor)
            {
                return true;
            }

            Activity? parentSpan = spans.FirstOrDefault(s =>
                s.TraceId == consumer.TraceId && s.SpanId == currentParent);
            if (parentSpan is null)
            {
                return false;
            }

            currentParent = parentSpan.ParentSpanId;
        }

        return false;
    }

    private static async Task<(ActivityTraceId TraceId, ActivitySpanId SpanId)> EnqueueWithProducerSpanAsync(NatsWorkQueue queue)
    {
        using Activity? producer = AgentSdkDiagnostics.ActivitySource.StartActivity("test.enqueue", ActivityKind.Producer);
        await Assert.That(producer).IsNotNull();
        producer!.AddBaggage("trace.key", "propagated-value");

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "trace-item-1",
            IdempotencyKey = "trace-idem-1",
            RootRunId = new RunId("run-trace"),
            PayloadType = "noop",
            PayloadJson = "{}",
            RequiredProvider = AgentProviderId.Claude,
        }).ConfigureAwait(false);

        return (producer.TraceId, producer.SpanId);
    }

    private static ActivityListener CreateAgentSdkListener(out List<Activity> recorded)
    {
        List<Activity> list = [];
        recorded = list;
        return new ActivityListener
        {
            ShouldListenTo = static source => string.Equals(source.Name, AgentSdkDiagnostics.InstrumentationName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => list.Add(a),
        };
    }
}
