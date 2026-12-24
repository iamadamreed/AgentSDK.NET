using System.Text;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Centralizes construction of every NATS subject, JetStream stream name, KV bucket name,
/// and object-store bucket name using a configurable prefix.
/// </summary>
public sealed class SubjectRegistry
{
    /// <summary>
    /// Initializes a new instance of <see cref="SubjectRegistry"/> from explicit prefix tokens.
    /// </summary>
    /// <param name="subjectPrefix">Root subject prefix (default <c>"ag"</c>).</param>
    /// <param name="streamPrefix">Optional uppercase stream/bucket prefix override.</param>
    public SubjectRegistry(string subjectPrefix = "ag", string? streamPrefix = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectPrefix);
        SubjectPrefix = SanitizeToken(subjectPrefix.Trim());
        StreamPrefix = string.IsNullOrWhiteSpace(streamPrefix)
            ? SubjectPrefix.ToUpperInvariant()
            : SanitizeToken(streamPrefix.Trim());
    }

    /// <summary>
    /// Initializes a new instance of <see cref="SubjectRegistry"/> from <see cref="NatsFabricOptions"/>.
    /// </summary>
    /// <param name="options">Fabric configuration options.</param>
    public SubjectRegistry(NatsFabricOptions options)
        : this(
            (options ?? throw new ArgumentNullException(nameof(options))).SubjectPrefix,
            options.StreamPrefix)
    {
    }

    /// <summary>Gets the sanitized root subject prefix.</summary>
    public string SubjectPrefix { get; }

    /// <summary>Gets the sanitized stream and bucket prefix.</summary>
    public string StreamPrefix { get; }

    /// <summary>Gets the durable send-inbox stream name (<c>&lt;P&gt;_SENDS</c>).</summary>
    public string SendsStream => $"{StreamPrefix}_SENDS";

    /// <summary>Gets the durable work-queue stream name (<c>&lt;P&gt;_FX</c>).</summary>
    public string WorkQueueStream => $"{StreamPrefix}_FX";

    /// <summary>Gets the durable run-input log stream name (<c>&lt;P&gt;_RUN_IN</c>).</summary>
    public string RunInputStream => $"{StreamPrefix}_RUN_IN";

    /// <summary>Gets the session registry KV bucket name (<c>&lt;P&gt;_SESSIONS</c>).</summary>
    public string SessionsBucket => $"{StreamPrefix}_SESSIONS";

    /// <summary>Gets the worker presence KV bucket name (<c>&lt;P&gt;_WORKERS</c>).</summary>
    public string WorkersBucket => $"{StreamPrefix}_WORKERS";

    /// <summary>Gets the capability registry KV bucket name (<c>&lt;P&gt;_CAPABILITIES</c>).</summary>
    public string CapabilitiesBucket => $"{StreamPrefix}_CAPABILITIES";

    /// <summary>Gets the metadata, locks, and quota KV bucket name (<c>&lt;P&gt;_META</c>).</summary>
    public string MetaBucket => $"{StreamPrefix}_META";

    /// <summary>Gets the content-addressed artifact Object Store bucket name (<c>&lt;P&gt;_ARTIFACTS</c>).</summary>
    public string ArtifactsBucket => $"{StreamPrefix}_ARTIFACTS";

    /// <summary>Returns the JetStream event stream name for <paramref name="sessionId"/>.</summary>
    public string SessionEventStream(SessionId sessionId) =>
        $"{StreamPrefix}_EV_{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the durable event subject for <paramref name="sessionId"/>.</summary>
    public string SessionEventSubject(SessionId sessionId) =>
        $"{SubjectPrefix}.ev.{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the Core NATS session-create RPC subject.</summary>
    public string SessionCreateSubject() => $"{SubjectPrefix}.session.create";

    /// <summary>Returns the Core NATS session-list RPC subject.</summary>
    public string SessionListSubject() => $"{SubjectPrefix}.session.list";

    /// <summary>Returns the worker-targeted session-create RPC subject.</summary>
    public string WorkerSessionCreateSubject(WorkerId workerId) =>
        $"{SubjectPrefix}.worker.{SanitizeToken(workerId.Value)}.session.create";

    /// <summary>Returns a session operation RPC subject (for example <c>send</c>, <c>snapshot</c>, <c>control</c>).</summary>
    public string SessionOperationSubject(SessionId sessionId, string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        return $"{SubjectPrefix}.session.{SanitizeToken(sessionId.Value)}.{SanitizeToken(operation)}";
    }

    /// <summary>Returns the durable send-inbox subject for <paramref name="sessionId"/>.</summary>
    public string SessionSendSubject(SessionId sessionId) =>
        $"{SubjectPrefix}.sends.{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the volatile live client fanout subject for <paramref name="clientId"/>.</summary>
    public string ClientLiveSubject(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        return $"{SubjectPrefix}.dev.{SanitizeToken(clientId)}.live";
    }

    /// <summary>Returns the durable run-input log subject for <paramref name="runId"/>.</summary>
    public string RunInputSubject(RunId runId) =>
        $"{SubjectPrefix}.run.in.{SanitizeToken(runId.Value)}";

    /// <summary>Returns a host-affinity work-queue subject for a specific worker and priority lane.</summary>
    public string WorkQueueHostSubject(WorkerId workerId, WorkPriorityLane lane) =>
        $"{SubjectPrefix}.fx.host.{SanitizeToken(workerId.Value)}.{LaneToken(lane)}";

    /// <summary>Returns the wildcard work-queue subject matching all lanes for <paramref name="workerId"/>.</summary>
    public string WorkQueueHostWildcard(WorkerId workerId) =>
        $"{SubjectPrefix}.fx.host.{SanitizeToken(workerId.Value)}.*";

    /// <summary>Returns a capability-pool work-queue subject.</summary>
    public string WorkQueuePoolSubject(string profile, string os, string harness, WorkPriorityLane lane)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(os);
        ArgumentException.ThrowIfNullOrWhiteSpace(harness);
        return $"{SubjectPrefix}.fx.pool.{SanitizeToken(profile)}.{SanitizeToken(os)}.{SanitizeToken(harness)}.{LaneToken(lane)}";
    }

    /// <summary>Returns the wildcard capability-pool work-queue subject matching all lanes.</summary>
    public string WorkQueuePoolWildcard(string profile, string os, string harness)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(os);
        ArgumentException.ThrowIfNullOrWhiteSpace(harness);
        return $"{SubjectPrefix}.fx.pool.{SanitizeToken(profile)}.{SanitizeToken(os)}.{SanitizeToken(harness)}.*";
    }

    /// <summary>Returns the wildcard subject covering every work-queue publish.</summary>
    public string WorkQueueAllWildcard() => $"{SubjectPrefix}.fx.>";

    /// <summary>Returns the JetStream max-deliveries advisory wildcard subject for <see cref="WorkQueueStream"/>.</summary>
    public string MaxDeliveriesAdvisorySubject() =>
        $"$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES.{WorkQueueStream}.>";

    /// <summary>
    /// Sanitizes an arbitrary identifier into a NATS subject and JetStream stream-safe token
    /// containing only ASCII letters, digits, <c>'-'</c>, and <c>'_'</c>.
    /// </summary>
    /// <param name="value">The raw token value.</param>
    /// <returns>The sanitized token.</returns>
    public static string SanitizeToken(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        StringBuilder builder = new(value.Length);
        foreach (char ch in value)
        {
            bool safe = ch is '-' or '_'
                || ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'z'
                || ch is >= 'A' and <= 'Z';
            builder.Append(safe ? ch : '_');
        }

        return builder.ToString();
    }

    /// <summary>Returns the lowercase lane token (<c>"p0"</c>, <c>"p1"</c>, or <c>"p2"</c>).</summary>
    /// <param name="lane">The work priority lane.</param>
    /// <returns>The subject lane token.</returns>
    public static string LaneToken(WorkPriorityLane lane) => lane switch
    {
        WorkPriorityLane.P0Interactive => "p0",
        WorkPriorityLane.P1InFlightAndWarmForks => "p1",
        WorkPriorityLane.P2BatchFactory => "p2",
        _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, "Unknown WorkPriorityLane value."),
    };
}
