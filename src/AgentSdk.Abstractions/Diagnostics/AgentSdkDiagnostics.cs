using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AgentSdk.Abstractions.Diagnostics;

/// <summary>
/// Zero-dependency BCL OpenTelemetry instrumentation and <c>gen_ai.*</c> semantic convention constants.
/// </summary>
public static class AgentSdkDiagnostics
{
    /// <summary>The shared <see cref="System.Diagnostics.ActivitySource"/> and <see cref="System.Diagnostics.Metrics.Meter"/> name.</summary>
    public const string InstrumentationName = "AgentSdk";

    /// <summary>Semantic tag for GenAI operation name.</summary>
    public const string OperationNameTag = "gen_ai.operation.name";

    /// <summary>Semantic tag for GenAI provider name.</summary>
    public const string ProviderNameTag = "gen_ai.provider.name";

    /// <summary>Semantic tag for canonical agent name.</summary>
    public const string AgentNameTag = "gen_ai.agent.name";

    /// <summary>Semantic tag for tool name.</summary>
    public const string ToolNameTag = "gen_ai.tool.name";

    /// <summary>Semantic tag for tool call identifier.</summary>
    public const string ToolCallIdTag = "gen_ai.tool.call.id";

    /// <summary>Semantic tag for session/conversation identifier.</summary>
    public const string ConversationIdTag = "gen_ai.conversation.id";

    /// <summary>Semantic tag for inclusive input token count.</summary>
    public const string InputTokensTag = "gen_ai.usage.input_tokens";

    /// <summary>Semantic tag for output token count.</summary>
    public const string OutputTokensTag = "gen_ai.usage.output_tokens";

    /// <summary>Semantic tag for prompt-cache read input token count.</summary>
    public const string CacheReadTokensTag = "gen_ai.usage.cache_read.input_tokens";

    /// <summary>Semantic tag for prompt-cache write input token count.</summary>
    public const string CacheWriteTokensTag = "gen_ai.usage.cache_write.input_tokens";

    /// <summary>Semantic tag for error type classification.</summary>
    public const string ErrorTypeTag = "error.type";

    /// <summary>Semantic tag for GenAI token type (<c>input</c>, <c>output</c>, etc.).</summary>
    public const string TokenTypeTag = "gen_ai.token.type";

    /// <summary>Semantic tag for operating-system process identifier.</summary>
    public const string ProcessPidTag = "process.pid";

    /// <summary>Semantic tag for supervised process exit reason.</summary>
    public const string ProcessExitReasonTag = "process.exit.reason";

    /// <summary>Semantic tag for process host backend kind.</summary>
    public const string ProcessHostKindTag = "process.host.kind";

    /// <summary>Semantic tag for CPU execution mode (<c>user</c> or <c>system</c>).</summary>
    public const string CpuModeTag = "cpu.mode";

    /// <summary>Semantic tag for watchdog termination reason.</summary>
    public const string WatchdogReasonTag = "watchdog.reason";

    /// <summary>Semantic tag for crash-loop circuit breaker partition name.</summary>
    public const string CircuitBreakerNameTag = "circuit_breaker.name";

    /// <summary>Semantic tag for crash-loop circuit breaker state.</summary>
    public const string CircuitBreakerStateTag = "circuit_breaker.state";

    /// <summary>Semantic tag for process reattach attempt outcome.</summary>
    public const string ReattachOutcomeTag = "reattach.outcome";

    /// <summary>Semantic tag for stream flow-control event kind.</summary>
    public const string FlowControlKindTag = "flow_control.kind";

    /// <summary>Semantic tag for the reason an account failover occurred.</summary>
    public const string AccountFailoverReasonTag = "account.failover.reason";

    /// <summary>Semantic tag for the outcome of an account pool selection attempt.</summary>
    public const string AccountPoolOutcomeTag = "account.pool.outcome";

    /// <summary>Histogram metric name for operation duration in seconds.</summary>
    public const string OperationDurationMetricName = "gen_ai.client.operation.duration";

    /// <summary>Histogram metric name for token usage counts.</summary>
    public const string TokenUsageMetricName = "gen_ai.client.token.usage";

    /// <summary>Counter metric name for cumulative process CPU time in seconds.</summary>
    public const string ProcessCpuTimeMetricName = "process.cpu.time";

    /// <summary>Histogram metric name for process memory usage in bytes.</summary>
    public const string ProcessMemoryUsageMetricName = "process.memory.usage";

    /// <summary>Counter metric name for supervised process launches.</summary>
    public const string ProcessLaunchesMetricName = "agentsdk.process.launches";

    /// <summary>Counter metric name for supervised process exits.</summary>
    public const string ProcessExitsMetricName = "agentsdk.process.exits";

    /// <summary>Counter metric name for watchdog-initiated process terminations.</summary>
    public const string ProcessWatchdogKillsMetricName = "agentsdk.process.watchdog_kills";

    /// <summary>Counter metric name for process reattach attempts.</summary>
    public const string ProcessReattachesMetricName = "agentsdk.process.reattaches";

    /// <summary>Counter metric name for circuit breaker state transitions.</summary>
    public const string CircuitBreakerTransitionsMetricName = "agentsdk.circuit_breaker.transitions";

    /// <summary>Counter metric name for flow-control drops or coalescing events.</summary>
    public const string FlowControlDropsMetricName = "agentsdk.flow_control.drops";

    /// <summary>Counter metric name for account pool selection attempts.</summary>
    public const string AccountPoolSelectionsMetricName = "agentsdk.account_pool.selections";

    /// <summary>Counter metric name for account failover events.</summary>
    public const string AccountFailoversMetricName = "agentsdk.account_pool.failovers";

    /// <summary>Activity span name emitted for individual LLM request attempts.</summary>
    public const string LlmRequestSpanName = "llm_request";

    /// <summary>Span event name emitted when an LLM request is retried.</summary>
    public const string LlmRequestRetryEventName = "llm_request.retry";

    /// <summary>Semantic tag recording the attempt number on per-call LLM spans.</summary>
    public const string RequestAttemptTag = "agentsdk.request.attempt";

    /// <summary>Environment variable controlling OTLP metrics temporality preference for child CLIs.</summary>
    public const string OtelMetricsTemporalityEnvVar = "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE";

    /// <summary>Cumulative temporality value recommended for agent OTel metrics.</summary>
    public const string CumulativeTemporalityValue = "cumulative";

    /// <summary>Counter metric name for unrecognized wire events decoded leniently.</summary>
    public const string UnknownEventsMetricName = "agentsdk.wire.unknown_events";

    /// <summary>Shared activity source for tracing agent turns and tool calls.</summary>
    public static readonly ActivitySource ActivitySource = new(InstrumentationName);

    /// <summary>Shared meter for recording GenAI duration and token histograms.</summary>
    public static readonly Meter Meter = new(InstrumentationName);

    /// <summary>Histogram recording turn operation duration in seconds.</summary>
    public static readonly Histogram<double> OperationDuration =
        Meter.CreateHistogram<double>(OperationDurationMetricName, unit: "s");

    /// <summary>Histogram recording input, output, and cache token usage.</summary>
    public static readonly Histogram<long> TokenUsage =
        Meter.CreateHistogram<long>(TokenUsageMetricName, unit: "{token}");

    /// <summary>Counter recording cumulative CPU time consumed by supervised processes in seconds.</summary>
    public static readonly Counter<double> ProcessCpuTime =
        Meter.CreateCounter<double>(ProcessCpuTimeMetricName, unit: "s");

    /// <summary>Histogram recording supervised process memory usage in bytes.</summary>
    public static readonly Histogram<long> ProcessMemoryUsage =
        Meter.CreateHistogram<long>(ProcessMemoryUsageMetricName, unit: "By");

    /// <summary>Counter recording supervised process launches.</summary>
    public static readonly Counter<long> ProcessLaunches =
        Meter.CreateCounter<long>(ProcessLaunchesMetricName, unit: "{process}");

    /// <summary>Counter recording supervised process exits.</summary>
    public static readonly Counter<long> ProcessExits =
        Meter.CreateCounter<long>(ProcessExitsMetricName, unit: "{process}");

    /// <summary>Counter recording watchdog-initiated process terminations.</summary>
    public static readonly Counter<long> ProcessWatchdogKills =
        Meter.CreateCounter<long>(ProcessWatchdogKillsMetricName, unit: "{kill}");

    /// <summary>Counter recording supervised process reattach attempts.</summary>
    public static readonly Counter<long> ProcessReattaches =
        Meter.CreateCounter<long>(ProcessReattachesMetricName, unit: "{reattach}");

    /// <summary>Counter recording crash-loop circuit breaker state transitions.</summary>
    public static readonly Counter<long> CircuitBreakerTransitions =
        Meter.CreateCounter<long>(CircuitBreakerTransitionsMetricName, unit: "{transition}");

    /// <summary>Counter recording flow-control dropped or throttled events.</summary>
    public static readonly Counter<long> FlowControlDrops =
        Meter.CreateCounter<long>(FlowControlDropsMetricName, unit: "{event}");

    /// <summary>Counter recording account pool selection attempts.</summary>
    public static readonly Counter<long> AccountPoolSelections =
        Meter.CreateCounter<long>(AccountPoolSelectionsMetricName, unit: "{selection}");

    /// <summary>Counter recording account failover events.</summary>
    public static readonly Counter<long> AccountFailovers =
        Meter.CreateCounter<long>(AccountFailoversMetricName, unit: "{failover}");

    /// <summary>Counter recording unrecognized wire events decoded leniently.</summary>
    public static readonly Counter<long> UnknownEvents =
        Meter.CreateCounter<long>(UnknownEventsMetricName, unit: "{event}");

    /// <summary>
    /// Computes the OTel-semconv inclusive input token count (uncached + cache read + cache writes).
    /// </summary>
    /// <param name="uncachedInputTokens">Uncached input token count.</param>
    /// <param name="cacheReadTokens">Prompt-cache read token count.</param>
    /// <param name="cacheWrite5mTokens">5-minute prompt-cache write token count.</param>
    /// <param name="cacheWrite1hTokens">1-hour prompt-cache write token count.</param>
    /// <returns>Total inclusive input tokens.</returns>
    public static long ComputeInclusiveInputTokens(
        ulong uncachedInputTokens,
        ulong cacheReadTokens,
        ulong cacheWrite5mTokens = 0,
        ulong cacheWrite1hTokens = 0) =>
        checked((long)(uncachedInputTokens + cacheReadTokens + cacheWrite5mTokens + cacheWrite1hTokens));

    /// <summary>
    /// Records OTel <c>gen_ai.client.token.usage</c> metrics with <c>input</c> inclusive of
    /// <c>uncached + cacheRead + cacheWrite5m + cacheWrite1h</c>, while preserving separate
    /// breakdown measurements for <c>cache_read</c>, <c>cache_write</c>, and <c>output</c>.
    /// </summary>
    /// <param name="providerName">GenAI provider identifier (<c>gen_ai.provider.name</c>).</param>
    /// <param name="uncachedInputTokens">Uncached input token count.</param>
    /// <param name="outputTokens">Output token count.</param>
    /// <param name="cacheReadTokens">Prompt-cache read input token count.</param>
    /// <param name="cacheWrite5mTokens">5-minute prompt-cache write input token count.</param>
    /// <param name="cacheWrite1hTokens">1-hour prompt-cache write input token count.</param>
    /// <param name="operationName">Optional GenAI operation name (<c>gen_ai.operation.name</c>).</param>
    /// <param name="activity">Optional span to stamp with inclusive input, output, and cache usage tags.</param>
    /// <returns>The computed inclusive input token count.</returns>
    public static long RecordInclusiveTokenUsage(
        string providerName,
        ulong uncachedInputTokens,
        ulong outputTokens,
        ulong cacheReadTokens = 0,
        ulong cacheWrite5mTokens = 0,
        ulong cacheWrite1hTokens = 0,
        string? operationName = null,
        Activity? activity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

        long inclusiveInput = ComputeInclusiveInputTokens(
            uncachedInputTokens,
            cacheReadTokens,
            cacheWrite5mTokens,
            cacheWrite1hTokens);
        long cacheWriteTotal = checked((long)(cacheWrite5mTokens + cacheWrite1hTokens));
        long outputTotal = checked((long)outputTokens);
        long cacheReadTotal = checked((long)cacheReadTokens);

        RecordTokenMeasurement(inclusiveInput, providerName, operationName, "input");
        RecordTokenMeasurement(outputTotal, providerName, operationName, "output");
        RecordTokenMeasurement(cacheReadTotal, providerName, operationName, "cache_read");
        RecordTokenMeasurement(cacheWriteTotal, providerName, operationName, "cache_write");

        if (activity is not null)
        {
            activity.SetTag(InputTokensTag, inclusiveInput);
            activity.SetTag(OutputTokensTag, outputTotal);
            activity.SetTag(CacheReadTokensTag, cacheReadTotal);
            activity.SetTag(CacheWriteTokensTag, cacheWriteTotal);
        }

        return inclusiveInput;
    }

    /// <summary>
    /// Starts a per-call <c>llm_request</c> client span on <see cref="ActivitySource"/>.
    /// </summary>
    /// <param name="providerName">GenAI provider identifier.</param>
    /// <param name="attempt">1-based attempt number for the LLM request.</param>
    /// <param name="operationName">Optional operation name; defaults to <see cref="LlmRequestSpanName"/>.</param>
    /// <param name="conversationId">Optional conversation or session identifier.</param>
    /// <param name="agentName">Optional canonical agent name.</param>
    /// <returns>The started activity, or <see langword="null"/> when no listener is sampling.</returns>
    public static Activity? StartLlmRequestActivity(
        string providerName,
        int attempt = 1,
        string? operationName = null,
        string? conversationId = null,
        string? agentName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        Activity? activity = ActivitySource.StartActivity(LlmRequestSpanName, ActivityKind.Client);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag(ProviderNameTag, providerName);
        activity.SetTag(OperationNameTag, string.IsNullOrWhiteSpace(operationName) ? LlmRequestSpanName : operationName);
        activity.SetTag(RequestAttemptTag, attempt);

        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            activity.SetTag(ConversationIdTag, conversationId);
        }

        if (!string.IsNullOrWhiteSpace(agentName))
        {
            activity.SetTag(AgentNameTag, agentName);
        }

        return activity;
    }

    /// <summary>
    /// Appends a structured <c>llm_request.retry</c> span event to <paramref name="activity"/>.
    /// </summary>
    /// <param name="activity">Target LLM request span, or <see langword="null"/> to no-op.</param>
    /// <param name="attempt">1-based attempt number that triggered the retry.</param>
    /// <param name="reason">Short non-PII classification for the retry.</param>
    public static void RecordLlmRetryEvent(Activity? activity, int attempt, string reason)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        if (activity is null)
        {
            return;
        }

        ActivityTagsCollection tags = new()
        {
            { RequestAttemptTag, attempt },
            { ErrorTypeTag, reason },
        };
        activity.AddEvent(new ActivityEvent(LlmRequestRetryEventName, tags: tags));
    }

    /// <summary>
    /// Populates child-process OpenTelemetry environment variables (<c>TRACEPARENT</c>, optional
    /// <c>TRACESTATE</c>, and <c>OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE=cumulative</c>)
    /// when tracing is active.
    /// </summary>
    /// <param name="environment">Target child process environment dictionary.</param>
    /// <param name="activity">Active activity to propagate; falls back to <see cref="Activity.Current"/> when <see langword="null"/>.</param>
    public static void ApplyOtelChildEnvironment(IDictionary<string, string> environment, Activity? activity)
    {
        ArgumentNullException.ThrowIfNull(environment);

        Activity? source = activity ?? Activity.Current;
        if (source is null)
        {
            return;
        }

        string? traceParent = FormatTraceParent(source);
        if (string.IsNullOrEmpty(traceParent))
        {
            return;
        }

        environment["TRACEPARENT"] = traceParent;
        if (!string.IsNullOrWhiteSpace(source.TraceStateString))
        {
            environment["TRACESTATE"] = source.TraceStateString;
        }

        environment[OtelMetricsTemporalityEnvVar] = CumulativeTemporalityValue;
    }

    private static void RecordTokenMeasurement(
        long value,
        string providerName,
        string? operationName,
        string tokenType)
    {
        if (value <= 0)
        {
            return;
        }

        TagList tags = new()
        {
            { ProviderNameTag, providerName },
            { TokenTypeTag, tokenType },
        };
        if (!string.IsNullOrWhiteSpace(operationName))
        {
            tags.Add(OperationNameTag, operationName);
        }

        TokenUsage.Record(value, in tags);
    }

    private static string? FormatTraceParent(Activity activity)
    {
        if (activity.IdFormat == ActivityIdFormat.W3C && !string.IsNullOrEmpty(activity.Id))
        {
            return activity.Id;
        }

        if (activity.TraceId == default || activity.SpanId == default)
        {
            return null;
        }

        return string.Create(
            55,
            (activity.TraceId, activity.SpanId, (byte)activity.ActivityTraceFlags),
            static (span, state) =>
            {
                span[0] = '0';
                span[1] = '0';
                span[2] = '-';
                Span<byte> traceBytes = stackalloc byte[16];
                state.TraceId.CopyTo(traceBytes);
                Convert.TryToHexStringLower(traceBytes, span[3..35], out _);
                span[35] = '-';
                Span<byte> spanBytes = stackalloc byte[8];
                state.SpanId.CopyTo(spanBytes);
                Convert.TryToHexStringLower(spanBytes, span[36..52], out _);
                span[52] = '-';
                state.Item3.TryFormat(span[53..55], out _, "x2", System.Globalization.CultureInfo.InvariantCulture);
            });
    }
}
