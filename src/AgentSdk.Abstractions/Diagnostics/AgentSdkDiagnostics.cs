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

    /// <summary>Histogram metric name for operation duration in seconds.</summary>
    public const string OperationDurationMetricName = "gen_ai.client.operation.duration";

    /// <summary>Histogram metric name for token usage counts.</summary>
    public const string TokenUsageMetricName = "gen_ai.client.token.usage";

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
}
