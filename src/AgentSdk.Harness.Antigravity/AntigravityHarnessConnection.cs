using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Acp;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Antigravity;

/// <summary>
/// Antigravity-specific ACP v1 connection that configures <c>systemPrompt.append</c>,
/// classifies built-in Antigravity tool names, and extracts <c>_meta.antigravity.turnUsage</c> metrics.
/// </summary>
/// <remarks>
/// Appends <see cref="HarnessStartSpec.SystemPromptSnapshot"/> via <c>_meta.antigravity.systemPrompt.append</c>
/// strictly on <see cref="StartMode.New"/> (verified on <c>agy 1.6.3</c> that <c>session/resume</c> and
/// <c>session/fork</c> additively append on top of existing history), maps <c>call_mcp_tool</c> to
/// <see cref="CanonicalToolKind.McpTool"/>, and inspects both notifications and <c>session/prompt</c> responses for
/// <c>_meta.antigravity.turnUsage</c> without double-counting <c>thoughtTokens</c> into <c>OutputTokens</c>.
/// </remarks>
public sealed class AntigravityHarnessConnection : AcpHarnessConnectionBase, IHarnessConnection
{
    private const string DefaultJournalEpoch = "acp";
    private readonly Queue<string> _pendingSendKeys = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="AntigravityHarnessConnection"/> class.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="rpc">The JSON-RPC 2.0 connection bound to process stdin.</param>
    /// <param name="permissionCallback">The runtime permission evaluator.</param>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    public AntigravityHarnessConnection(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback,
        TimeProvider? timeProvider = null)
        : base(spec, rpc, permissionCallback, AntigravityHarnessDriver.Capabilities, timeProvider)
    {
    }

    async ValueTask IHarnessConnection.SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct)
    {
        await base.SendPromptAsync(prompt, sendKey, ct).ConfigureAwait(false);
        _pendingSendKeys.Enqueue(sendKey);
    }

    async ValueTask<IReadOnlyList<AgentEvent>> IHarnessConnection.OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct)
    {
        IReadOnlyList<AgentEvent> baseEvents = await base.OnLineAsync(lineNumber, line, readAtUtc, ct)
            .ConfigureAwait(false);

        return baseEvents.Count == 0
            ? baseEvents
            : AugmentTurnCompletionUsage(baseEvents, line, lineNumber, readAtUtc);
    }

    private IReadOnlyList<AgentEvent> AugmentTurnCompletionUsage(
        IReadOnlyList<AgentEvent> baseEvents,
        ReadOnlyMemory<byte> line,
        ulong lineNumber,
        DateTimeOffset readAtUtc)
    {
        int completedTurnIndex = -1;
        string? completedTurnId = null;
        bool hasUsageEvent = false;

        for (int i = 0; i < baseEvents.Count; i++)
        {
            switch (baseEvents[i])
            {
                case UsageObservedEvent:
                    hasUsageEvent = true;
                    break;
                case TurnEvent { IsCompleted: true } turnEvent:
                    completedTurnIndex = i;
                    completedTurnId = turnEvent.TurnId;
                    break;
            }
        }

        if (completedTurnIndex < 0)
        {
            return baseEvents;
        }

        if (_pendingSendKeys.Count > 0)
        {
            _pendingSendKeys.Dequeue();
        }

        if (hasUsageEvent || line.IsEmpty
            || !TryExtractResponseTurnUsage(line, completedTurnId ?? "turn-0", lineNumber, readAtUtc, baseEvents.Count, out UsageObservedEvent? usageEvent))
        {
            return baseEvents;
        }

        List<AgentEvent> merged = new(baseEvents.Count + 1);
        for (int i = 0; i < baseEvents.Count; i++)
        {
            if (i == completedTurnIndex)
            {
                merged.Add(usageEvent!);
            }

            merged.Add(baseEvents[i]);
        }

        return merged;
    }

    /// <summary>
    /// Maps a canonical <see cref="ReasoningEffort"/> level to Antigravity's ACP <c>thought_level</c> value.
    /// </summary>
    /// <param name="effort">The canonical reasoning effort level.</param>
    /// <returns>The wire value (<c>low</c>, <c>medium</c>, <c>high</c>, or <c>xhigh</c>).</returns>
    public static string MapReasoningEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unsupported reasoning effort level."),
    };

    /// <inheritdoc />
    protected override IReadOnlyList<KeyValuePair<string, string>> GetInitialSessionConfigOptions(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        List<KeyValuePair<string, string>> options = [];
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            options.Add(new KeyValuePair<string, string>("model", spec.Model));
        }

        if (spec.Effort is { } effort)
        {
            options.Add(new KeyValuePair<string, string>("thought_level", MapReasoningEffort(effort)));
        }

        return options;
    }

    /// <inheritdoc />
    protected override void WriteSessionOpenMeta(Utf8JsonWriter writer, HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(spec);

        // Live-verified on agy 1.6.3: systemPrompt.append is additive on session/resume and session/fork.
        if (spec.Mode != StartMode.New || string.IsNullOrWhiteSpace(spec.SystemPromptSnapshot))
        {
            return;
        }

        writer.WritePropertyName("_meta"u8);
        writer.WriteStartObject();
        writer.WritePropertyName("antigravity"u8);
        writer.WriteStartObject();
        writer.WritePropertyName("systemPrompt"u8);
        writer.WriteStartObject();
        writer.WriteString("append"u8, spec.SystemPromptSnapshot);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <inheritdoc />
    protected override CanonicalToolKind MapCanonicalToolKind(string rawToolName)
    {
        if (string.IsNullOrWhiteSpace(rawToolName))
        {
            return CanonicalToolKind.Unknown;
        }

        if (string.Equals(rawToolName, "read_file", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileRead;
        }

        if (string.Equals(rawToolName, "grep_search", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawToolName, "find_by_name", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileSearch;
        }

        if (string.Equals(rawToolName, "edit_file", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawToolName, "write_file", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileWrite;
        }

        if (string.Equals(rawToolName, "run_command", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.ShellExec;
        }

        if (string.Equals(rawToolName, "search_web", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebSearch;
        }

        if (string.Equals(rawToolName, "call_mcp_tool", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        return base.MapCanonicalToolKind(rawToolName);
    }

    /// <inheritdoc />
    protected override bool TryExtractProviderEvents(
        string method,
        JsonElement parameters,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (AgentEvent existing in events)
        {
            if (existing is UsageObservedEvent)
            {
                return false;
            }
        }

        if (!TryGetAntigravityTurnUsage(parameters, out JsonElement turnUsage)
            && !(parameters.TryGetProperty("update"u8, out JsonElement update)
                && update.ValueKind == JsonValueKind.Object
                && TryGetAntigravityTurnUsage(update, out turnUsage)))
        {
            return false;
        }

        string defaultTurnId = _pendingSendKeys.TryPeek(out string? activeKey) && !string.IsNullOrWhiteSpace(activeKey)
            ? activeKey
            : "turn-0";

        if (!TryBuildUsageEvent(
                turnUsage,
                defaultTurnId,
                sourceLine,
                readAtUtc,
                events.Count,
                out UsageObservedEvent? usageEvent))
        {
            return false;
        }

        events.Add(usageEvent!);
        return true;
    }

    private bool TryExtractResponseTurnUsage(
        ReadOnlyMemory<byte> line,
        string turnId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex,
        out UsageObservedEvent? usageEvent)
    {
        usageEvent = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("result"u8, out JsonElement result)
                || result.ValueKind != JsonValueKind.Object
                || !TryGetAntigravityTurnUsage(result, out JsonElement turnUsage))
            {
                return false;
            }

            return TryBuildUsageEvent(turnUsage, turnId, lineNumber, readAtUtc, eventIndex, out usageEvent);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool TryBuildUsageEvent(
        JsonElement turnUsage,
        string defaultTurnId,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        int eventIndex,
        out UsageObservedEvent? usageEvent)
    {
        usageEvent = null;
        TurnUsageMetrics metrics = ExtractTurnUsageMetrics(turnUsage);
        if (!metrics.HasData)
        {
            return false;
        }

        string turnId = GetString(turnUsage, "turnId"u8)
            ?? GetString(turnUsage, "turn_id"u8)
            ?? defaultTurnId;
        string model = GetString(turnUsage, "model"u8) ?? Spec.Model ?? "unknown";

        usageEvent = new UsageObservedEvent
        {
            SessionId = Spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = Spec.AgentEpoch,
            SourceLine = sourceLine,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = TimeProvider.GetUtcNow(),
            EventId = NextEventId(sourceLine, eventIndex),
            TurnId = turnId,
            Model = model,
            InputTokens = metrics.InputTokens,
            OutputTokens = metrics.OutputTokens,
            CacheReadTokens = metrics.CacheReadTokens,
            CacheWrite5mTokens = metrics.CacheWrite5mTokens,
            CacheWrite1hTokens = metrics.CacheWrite1hTokens,
            ContextWindowTokens = metrics.ContextWindowTokens,
            EstimatedCostUsd = metrics.EstimatedCostUsd,
            IsTurnTotal = true,
        };
        return true;
    }

    private static TurnUsageMetrics ExtractTurnUsageMetrics(JsonElement turnUsage)
    {
        ulong inputTokens = GetOptionalUInt64(turnUsage, "inputTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "input_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "promptTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "prompt_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "used"u8)
            ?? 0;
        // Live-verified on agy 1.6.3: totalTokens = inputTokens + cachedReadTokens + outputTokens; thoughtTokens is a subset of outputTokens.
        ulong outputTokens = GetOptionalUInt64(turnUsage, "outputTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "output_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "completionTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "completion_tokens"u8)
            ?? 0;
        ulong cacheReadTokens = GetOptionalUInt64(turnUsage, "cacheReadTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cachedReadTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cache_read_input_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cachedInputTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cached_input_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cachedTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cached_tokens"u8)
            ?? 0;
        ulong cacheWrite5mTokens = GetOptionalUInt64(turnUsage, "cacheWrite5mTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cacheWriteTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cachedWriteTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cache_creation_input_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cache_write_input_tokens"u8)
            ?? 0;
        ulong cacheWrite1hTokens = GetOptionalUInt64(turnUsage, "cacheWrite1hTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "cache_write_1h_tokens"u8)
            ?? 0;
        ulong contextWindowTokens = GetOptionalUInt64(turnUsage, "contextWindowTokens"u8)
            ?? GetOptionalUInt64(turnUsage, "context_window_tokens"u8)
            ?? GetOptionalUInt64(turnUsage, "size"u8)
            ?? 0;
        decimal? estimatedCostUsd = ExtractCostUsd(turnUsage);

        return new TurnUsageMetrics(
            inputTokens,
            outputTokens,
            cacheReadTokens,
            cacheWrite5mTokens,
            cacheWrite1hTokens,
            contextWindowTokens,
            estimatedCostUsd);
    }

    private readonly record struct TurnUsageMetrics(
        ulong InputTokens,
        ulong OutputTokens,
        ulong CacheReadTokens,
        ulong CacheWrite5mTokens,
        ulong CacheWrite1hTokens,
        ulong ContextWindowTokens,
        decimal? EstimatedCostUsd)
    {
        public bool HasData =>
            InputTokens != 0
            || OutputTokens != 0
            || CacheReadTokens != 0
            || CacheWrite5mTokens != 0
            || CacheWrite1hTokens != 0
            || ContextWindowTokens != 0
            || EstimatedCostUsd.HasValue;
    }

    private static bool TryGetAntigravityTurnUsage(JsonElement container, out JsonElement turnUsage)
    {
        if (container.TryGetProperty("_meta"u8, out JsonElement meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("antigravity"u8, out JsonElement antigravity)
            && antigravity.ValueKind == JsonValueKind.Object
            && antigravity.TryGetProperty("turnUsage"u8, out turnUsage)
            && turnUsage.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        turnUsage = default;
        return false;
    }

    private static decimal? ExtractCostUsd(JsonElement usage)
    {
        if (usage.TryGetProperty("cost"u8, out JsonElement costElement)
            && costElement.ValueKind == JsonValueKind.Object
            && costElement.TryGetProperty("amount"u8, out JsonElement amountElement)
            && amountElement.TryGetDecimal(out decimal parsedAmount))
        {
            return parsedAmount;
        }

        if (usage.TryGetProperty("estimatedCostUsd"u8, out JsonElement directCost)
            && directCost.TryGetDecimal(out decimal parsedDirect))
        {
            return parsedDirect;
        }

        return usage.TryGetProperty("estimated_cost_usd"u8, out JsonElement snakeCost)
            && snakeCost.TryGetDecimal(out decimal parsedSnake)
            ? parsedSnake
            : null;
    }

    private static ulong? GetOptionalUInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetUInt64(out ulong parsed)
            ? parsed
            : null;

    private static string? GetString(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
