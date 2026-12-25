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
}
