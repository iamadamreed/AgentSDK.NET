using System.Buffers;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Fabric;

/// <summary>
/// Centralizes construction of every NATS subject, JetStream stream name, KV bucket name,
/// and object-store bucket name using a configurable prefix.
/// </summary>
public sealed class SubjectRegistry
{
    private static readonly SearchValues<char> SafeTokenChars =
        SearchValues.Create("-_0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private readonly string _eventsAllWildcard;
    private readonly string _inboxAllWildcard;
    private readonly string _gatesAllWildcard;
    private readonly string _schedulesAllWildcard;
    private readonly string _capVersionsAllWildcard;
    private readonly string _sessionCreateSubject;
    private readonly string _sessionListSubject;
    private readonly string _workQueueAllWildcard;
    private readonly string _maxDeliveriesAdvisorySubject;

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

        EventsStream = $"{StreamPrefix}_EVENTS";
        InboxStream = $"{StreamPrefix}_INBOX";
        GatesStream = $"{StreamPrefix}_GATES";
        SchedulesStream = $"{StreamPrefix}_SCHEDULES";
        CapVersionsStream = $"{StreamPrefix}_CAP_VERSIONS";
        SendsStream = $"{StreamPrefix}_SENDS";
        WorkQueueStream = $"{StreamPrefix}_FX";
        RunInputStream = $"{StreamPrefix}_RUN_IN";

        SessionsBucket = $"{StreamPrefix}_SESSIONS";
        WorkersBucket = $"{StreamPrefix}_WORKERS";
        CapabilitiesBucket = $"{StreamPrefix}_CAPABILITIES";
        LeasesBucket = $"{StreamPrefix}_LEASES";
        MetaBucket = $"{StreamPrefix}_META";
        ArtifactsBucket = $"{StreamPrefix}_ARTIFACTS";

        _eventsAllWildcard = $"{SubjectPrefix}.ev.>";
        _inboxAllWildcard = $"{SubjectPrefix}.inbox.>";
        _gatesAllWildcard = $"{SubjectPrefix}.gate.>";
        _schedulesAllWildcard = $"{SubjectPrefix}.sched.>";
        _capVersionsAllWildcard = $"{SubjectPrefix}.capver.>";
        _sessionCreateSubject = $"{SubjectPrefix}.session.create";
        _sessionListSubject = $"{SubjectPrefix}.session.list";
        _workQueueAllWildcard = $"{SubjectPrefix}.fx.>";
        _maxDeliveriesAdvisorySubject = $"$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES.{WorkQueueStream}.>";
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

    /// <summary>Gets the consolidated durable session event stream name (<c>&lt;P&gt;_EVENTS</c>).</summary>
    public string EventsStream { get; }

    /// <summary>Gets the durable agent-to-agent inbox stream name (<c>&lt;P&gt;_INBOX</c>).</summary>
    public string InboxStream { get; }

    /// <summary>Gets the durable human-gate stream name (<c>&lt;P&gt;_GATES</c>).</summary>
    public string GatesStream { get; }

    /// <summary>Gets the durable scheduled-messages stream name (<c>&lt;P&gt;_SCHEDULES</c>).</summary>
    public string SchedulesStream { get; }

    /// <summary>Gets the immutable capability-versions stream name (<c>&lt;P&gt;_CAP_VERSIONS</c>).</summary>
    public string CapVersionsStream { get; }

    /// <summary>Gets the durable send-inbox stream name (<c>&lt;P&gt;_SENDS</c>).</summary>
    public string SendsStream { get; }

    /// <summary>Gets the durable work-queue stream name (<c>&lt;P&gt;_FX</c>).</summary>
    public string WorkQueueStream { get; }

    /// <summary>Gets the durable run-input log stream name (<c>&lt;P&gt;_RUN_IN</c>).</summary>
    public string RunInputStream { get; }

    /// <summary>Gets the session registry KV bucket name (<c>&lt;P&gt;_SESSIONS</c>).</summary>
    public string SessionsBucket { get; }

    /// <summary>Gets the worker presence KV bucket name (<c>&lt;P&gt;_WORKERS</c>).</summary>
    public string WorkersBucket { get; }

    /// <summary>Gets the capability registry KV bucket name (<c>&lt;P&gt;_CAPABILITIES</c>).</summary>
    public string CapabilitiesBucket { get; }

    /// <summary>Gets the distributed account/session lease KV bucket name (<c>&lt;P&gt;_LEASES</c>).</summary>
    public string LeasesBucket { get; }

    /// <summary>Gets the metadata, locks, and quota KV bucket name (<c>&lt;P&gt;_META</c>).</summary>
    public string MetaBucket { get; }

    /// <summary>Gets the content-addressed artifact Object Store bucket name (<c>&lt;P&gt;_ARTIFACTS</c>).</summary>
    public string ArtifactsBucket { get; }

    /// <summary>Returns the JetStream event stream name for <paramref name="sessionId"/>.</summary>
    public string SessionEventStream(SessionId sessionId) =>
        $"{StreamPrefix}_EV_{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the wildcard subject covering every durable session event stream publish.</summary>
    public string EventsAllWildcard() => _eventsAllWildcard;

    /// <summary>Returns the durable agent-to-agent inbox subject for <paramref name="sessionId"/> and <paramref name="lane"/>.</summary>
    public string InboxSubject(SessionId sessionId, string lane = "p1")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lane);
        return $"{SubjectPrefix}.inbox.{SanitizeToken(sessionId.Value)}.{SanitizeToken(lane)}";
    }

    /// <summary>Returns the wildcard inbox subject matching all lanes for <paramref name="sessionId"/>.</summary>
    public string InboxSessionWildcard(SessionId sessionId) =>
        $"{SubjectPrefix}.inbox.{SanitizeToken(sessionId.Value)}.*";

    /// <summary>Returns the wildcard subject covering every agent inbox message.</summary>
    public string InboxAllWildcard() => _inboxAllWildcard;

    /// <summary>Returns the wildcard subject covering every durable human gate message.</summary>
    public string GatesAllWildcard() => _gatesAllWildcard;

    /// <summary>Returns the durable human gate subject for <paramref name="runId"/> and <paramref name="gateId"/>.</summary>
    public string GateSubject(RunId runId, string gateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gateId);
        return $"{SubjectPrefix}.gate.{SanitizeToken(runId.Value)}.{SanitizeToken(gateId)}";
    }

    /// <summary>Returns the kill-switch cancellation subject for <paramref name="sessionId"/>.</summary>
    public string RunCancelSubject(SessionId sessionId) =>
        $"{SubjectPrefix}.run.cancel.{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the volatile agent status broadcast subject for <paramref name="runId"/> and <paramref name="sessionId"/>.</summary>
    public string AgentStatusSubject(RunId runId, SessionId sessionId) =>
        $"{SubjectPrefix}.status.{SanitizeToken(runId.Value)}.{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the NATS-tunneled MCP gateway request subject for <paramref name="gatewayId"/> and <paramref name="server"/>.</summary>
    public string McpRequestSubject(string gatewayId, string server)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayId);
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        return $"{SubjectPrefix}.mcp.{SanitizeToken(gatewayId)}.{SanitizeToken(server)}.req";
    }

    /// <summary>Returns the wildcard subject covering every scheduled message publish.</summary>
    public string SchedulesAllWildcard() => _schedulesAllWildcard;

    /// <summary>Returns the wildcard subject covering every immutable capability version publish.</summary>
    public string CapVersionsAllWildcard() => _capVersionsAllWildcard;

    /// <summary>Returns the durable event subject for <paramref name="sessionId"/>.</summary>
    public string SessionEventSubject(SessionId sessionId) =>
        $"{SubjectPrefix}.ev.{SanitizeToken(sessionId.Value)}";

    /// <summary>Returns the Core NATS session-create RPC subject.</summary>
    public string SessionCreateSubject() => _sessionCreateSubject;

    /// <summary>Returns the Core NATS session-list RPC subject.</summary>
    public string SessionListSubject() => _sessionListSubject;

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

    /// <summary>Returns a strict no-failover work-queue subject for a specific worker and priority lane.</summary>
    public string WorkQueueStrictHostSubject(WorkerId workerId, WorkPriorityLane lane) =>
        $"{SubjectPrefix}.fx.host.{SanitizeToken(workerId.Value)}.{LaneToken(lane)}_strict";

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
    public string WorkQueueAllWildcard() => _workQueueAllWildcard;

    /// <summary>Returns the JetStream max-deliveries advisory wildcard subject for <see cref="WorkQueueStream"/>.</summary>
    public string MaxDeliveriesAdvisorySubject() => _maxDeliveriesAdvisorySubject;

    /// <summary>
    /// Sanitizes an arbitrary identifier into a NATS subject and JetStream stream-safe token
    /// containing only ASCII letters, digits, <c>'-'</c>, and <c>'_'</c>.
    /// </summary>
    /// <param name="value">The raw token value.</param>
    /// <returns>The sanitized token.</returns>
    public static string SanitizeToken(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        int firstInvalid = value.AsSpan().IndexOfAnyExcept(SafeTokenChars);
        if (firstInvalid < 0)
        {
            return value;
        }

        return string.Create(
            value.Length,
            (value, firstInvalid),
            static (dst, state) =>
            {
                ReadOnlySpan<char> src = state.value.AsSpan();
                src[..state.firstInvalid].CopyTo(dst);
                dst[state.firstInvalid] = '_';
                for (int i = state.firstInvalid + 1; i < src.Length; i++)
                {
                    char ch = src[i];
                    dst[i] = SafeTokenChars.Contains(ch) ? ch : '_';
                }
            });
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
