using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Harness.Claude;

/// <summary>
/// Live protocol connection translating Claude Code <c>stream-json</c> NDJSON frames to and from
/// normalized <see cref="AgentEvent"/> records.
/// </summary>
/// <remarks>
/// <para>
/// On <c>result</c> frames, <c>usage.cache_creation.ephemeral_5m_input_tokens</c> and
/// <c>ephemeral_1h_input_tokens</c> populate separate TTL buckets on <see cref="UsageObservedEvent"/>;
/// if the breakdown object is absent, <c>cache_creation_input_tokens</c> falls back to the 5-minute bucket.
/// </para>
/// <para>
/// <c>result.total_cost_usd</c> is cumulative per Claude CLI process epoch (verified on <c>claude 2.1.357</c>),
/// so <see cref="UsageObservedEvent.EstimatedCostUsd"/> emits the non-negative delta since the previous
/// <c>result</c> frame on this connection.
/// </para>
/// </remarks>
public sealed class ClaudeHarnessConnection : IHarnessConnection
{
    private const string InitRequestId = "init-1";
    private const string YieldWaitSentinel = "__YIELD_WAIT__";
    private static readonly AccountId s_defaultAccountId = new("default");
    private static readonly string[] s_commandInputKeys = ["command", "cmd"];
    private static readonly string[] s_pathOrUrlInputKeys = ["file_path", "path", "url", "pattern"];
    private static readonly string[] s_shellSeparators = ["&&", "||", ";", "|", "\n"];

    private readonly HarnessStartSpec _spec;
    private readonly ILineWriter _stdin;
    private readonly IRuntimePermissionCallback _permissionCallback;
    private readonly TimeProvider _timeProvider;
    private readonly string _journalEpoch;
    private readonly Dictionary<int, ulong> _blockByteOffsets = [];

    private ulong _lastLineNumber;
    private ulong _turnCounter;
    private ulong _controlRequestCounter;
    private string _vendorSessionId;
    private string _activeTurnId = "turn-0";
    private string? _activePromptKey;
    private string? _currentModel;
    private DateTimeOffset? _lastQuotaResetAtUtc;
    private decimal _lastCumulativeCostUsd;
    private bool _inTurn;
    private bool _yieldDetected;

    /// <summary>
    /// Initializes a new instance of <see cref="ClaudeHarnessConnection"/>.
    /// </summary>
    /// <param name="spec">The session start specification.</param>
    /// <param name="stdin">Writer connected to the Claude process standard input.</param>
    /// <param name="permissionCallback">Callback evaluating runtime <c>can_use_tool</c> requests.</param>
    /// <param name="negotiatedCapabilities">Optional capabilities override; defaults to static Claude capabilities.</param>
    /// <param name="initialLastLineNumber">Last already-processed stdout line number for replay deduplication.</param>
    /// <param name="timeProvider">Optional time provider used for exit event timestamps.</param>
    public ClaudeHarnessConnection(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        AgentCapabilities? negotiatedCapabilities = null,
        ulong initialLastLineNumber = 0,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(permissionCallback);

        _spec = spec;
        _stdin = stdin;
        _permissionCallback = permissionCallback;
        NegotiatedCapabilities = negotiatedCapabilities ?? ClaudeHarnessDriver.Capabilities;
        _vendorSessionId = spec.VendorSessionId;
        _lastLineNumber = initialLastLineNumber;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _journalEpoch = string.Create(CultureInfo.InvariantCulture, $"a{spec.AgentEpoch}");
        _currentModel = spec.Model;
    }

    /// <inheritdoc />
    public AgentCapabilities NegotiatedCapabilities { get; }

    /// <inheritdoc />
    public string VendorSessionId => _vendorSessionId;

    /// <inheritdoc />
    public bool IsQuiet => !_inTurn;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct = default)
    {
        if (lineNumber <= _lastLineNumber)
        {
            return [];
        }

        _lastLineNumber = lineNumber;

        if (IsWhitespaceOnly(line.Span))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            return
            [
                new NoticeEvent
                {
                    SessionId = _spec.SessionId,
                    Sequence = 0,
                    JournalEpoch = _journalEpoch,
                    AgentEpoch = _spec.AgentEpoch,
                    SourceLine = lineNumber,
                    SourceTimestampUtc = readAtUtc,
                    PublishedAtUtc = readAtUtc,
                    EventId = FormatEventId(lineNumber, 0),
                    Level = "warning",
                    Code = "claude.parse_error",
                    Message = ex.Message,
                },
            ];
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            string? frameType = GetOptionalString(root, "type");
            return frameType switch
            {
                "system" => HandleSystemFrame(root, lineNumber, readAtUtc),
                "stream_event" => HandleStreamEvent(root, lineNumber, readAtUtc),
                "assistant" => HandleAssistantFrame(root, lineNumber, readAtUtc),
                "user" => HandleUserFrame(root, lineNumber, readAtUtc),
                "rate_limit_event" => HandleRateLimitFrame(root, lineNumber, readAtUtc),
                "control_request" => await HandleControlRequestAsync(root, ct).ConfigureAwait(false),
                "result" => HandleResultFrame(root, lineNumber, readAtUtc),
                _ => [],
            };
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo)
    {
        ArgumentNullException.ThrowIfNull(exitInfo);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        bool wasInTurn = _inTurn;
        _inTurn = false;
        _yieldDetected = false;
        _blockByteOffsets.Clear();

        List<AgentEvent> events =
        [
            new AgentProcessEvent
            {
                SessionId = _spec.SessionId,
                Sequence = 0,
                JournalEpoch = _journalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = _lastLineNumber,
                SourceTimestampUtc = now,
                PublishedAtUtc = now,
                EventId = FormatExitEventId(0),
                Phase = "exited",
                VendorSessionId = _vendorSessionId,
                ExitReason = exitInfo.Reason,
                ExitCode = exitInfo.ExitCode,
            },
        ];

        if (wasInTurn)
        {
            events.Add(new TurnEvent
            {
                SessionId = _spec.SessionId,
                Sequence = 0,
                JournalEpoch = _journalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = _lastLineNumber,
                SourceTimestampUtc = now,
                PublishedAtUtc = now,
                EventId = FormatExitEventId(1),
                TurnId = _activeTurnId,
                IsCompleted = true,
                PromptKey = _activePromptKey,
                Outcome = TurnOutcome.ProcessExit,
                StopReason = exitInfo.Reason.ToString(),
            });
            _activePromptKey = null;
        }

        return events;
    }

    /// <inheritdoc />
    public async ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sendKey);

        _turnCounter++;
        _activeTurnId = string.Create(CultureInfo.InvariantCulture, $"turn-{_turnCounter}");
        _activePromptKey = sendKey;
        _inTurn = true;
        _yieldDetected = false;
        _lastQuotaResetAtUtc = null;
        _blockByteOffsets.Clear();

        ReadOnlyMemory<byte> payload = BuildJsonPayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "user");
            writer.WritePropertyName("message");
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WritePropertyName("content");
            WritePromptContent(writer, prompt);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });

        await _stdin.WriteLineAsync(payload, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask CancelTurnAsync(CancellationToken ct = default)
    {
        _controlRequestCounter++;
        string requestId = string.Create(CultureInfo.InvariantCulture, $"interrupt-{_controlRequestCounter}");

        ReadOnlyMemory<byte> payload = BuildJsonPayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "control_request");
            writer.WriteString("request_id", requestId);
            writer.WritePropertyName("request");
            writer.WriteStartObject();
            writer.WriteString("subtype", "interrupt");
            writer.WriteEndObject();
            writer.WriteEndObject();
        });

        await _stdin.WriteLineAsync(payload, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask CloseAsync(CancellationToken ct = default)
    {
        _inTurn = false;
        _yieldDetected = false;
        _blockByteOffsets.Clear();
        return ValueTask.CompletedTask;
    }

    internal async ValueTask SendInitializeAsync(CancellationToken ct = default)
    {
        ReadOnlyMemory<byte> payload = BuildJsonPayload(static writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "control_request");
            writer.WriteString("request_id", InitRequestId);
            writer.WritePropertyName("request");
            writer.WriteStartObject();
            writer.WriteString("subtype", "initialize");
            writer.WriteEndObject();
            writer.WriteEndObject();
        });

        await _stdin.WriteLineAsync(payload, ct).ConfigureAwait(false);
    }

    private IReadOnlyList<AgentEvent> HandleSystemFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        string? subtype = GetOptionalString(root, "subtype");
        if (!string.Equals(subtype, "init", StringComparison.Ordinal))
        {
            return [];
        }

        string? sessionId = GetOptionalString(root, "session_id");
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _vendorSessionId = sessionId;
        }

        string? model = GetOptionalString(root, "model");
        if (!string.IsNullOrWhiteSpace(model))
        {
            _currentModel = model;
        }

        string? agentVersion = GetOptionalString(root, "claude_code_version");

        return
        [
            new AgentProcessEvent
            {
                SessionId = _spec.SessionId,
                Sequence = 0,
                JournalEpoch = _journalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = readAtUtc,
                EventId = FormatEventId(lineNumber, 0),
                Phase = "ready",
                VendorSessionId = _vendorSessionId,
                AgentVersion = agentVersion,
            },
        ];
    }

    private IReadOnlyList<AgentEvent> HandleStreamEvent(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        if (!root.TryGetProperty("event", out JsonElement eventElement) || eventElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        string? eventType = GetOptionalString(eventElement, "type");
        int blockIndex = GetOptionalInt32(eventElement, "index") ?? 0;

        if (string.Equals(eventType, "content_block_start", StringComparison.Ordinal))
        {
            _blockByteOffsets[blockIndex] = 0;
            return [];
        }

        if (!string.Equals(eventType, "content_block_delta", StringComparison.Ordinal) ||
            !eventElement.TryGetProperty("delta", out JsonElement deltaElement) ||
            deltaElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        string? deltaText = ExtractDeltaText(deltaElement);
        if (string.IsNullOrEmpty(deltaText))
        {
            return [];
        }

        ulong byteOffset = _blockByteOffsets.GetValueOrDefault(blockIndex);
        _blockByteOffsets[blockIndex] = byteOffset + (ulong)Encoding.UTF8.GetByteCount(deltaText);

        return
        [
            new ContentDeltaEvent
            {
                SessionId = _spec.SessionId,
                Sequence = 0,
                JournalEpoch = _journalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = readAtUtc,
                EventId = FormatEventId(lineNumber, 0),
                ItemId = string.Create(CultureInfo.InvariantCulture, $"{_activeTurnId}:block:{blockIndex}"),
                ByteOffset = byteOffset,
                DeltaText = deltaText,
            },
        ];
    }

    private static string? ExtractDeltaText(JsonElement deltaElement)
    {
        string? deltaType = GetOptionalString(deltaElement, "type");
        return deltaType switch
        {
            "text_delta" => GetOptionalString(deltaElement, "text"),
            "thinking_delta" => GetOptionalString(deltaElement, "thinking"),
            "input_json_delta" => GetOptionalString(deltaElement, "partial_json"),
            _ => GetOptionalString(deltaElement, "text"),
        };
    }

    private List<AgentEvent> HandleAssistantFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        if (!root.TryGetProperty("message", out JsonElement message) || message.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        string? model = GetOptionalString(message, "model");
        if (!string.IsNullOrWhiteSpace(model))
        {
            _currentModel = model;
        }

        if (!message.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        _inTurn = true;
        string messageId = GetOptionalString(message, "id")
            ?? string.Create(CultureInfo.InvariantCulture, $"assistant:{lineNumber}");

        List<AgentEvent> events = [];
        int blockIdx = 0;
        foreach (JsonElement block in content.EnumerateArray())
        {
            TranscriptItemEvent? item = CreateAssistantBlockEvent(block, messageId, blockIdx, lineNumber, events.Count, readAtUtc);
            if (item is not null)
            {
                events.Add(item);
            }

            blockIdx++;
        }

        return events;
    }

    private TranscriptItemEvent? CreateAssistantBlockEvent(
        JsonElement block,
        string messageId,
        int blockIdx,
        ulong lineNumber,
        int eventIdx,
        DateTimeOffset readAtUtc)
    {
        if (block.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? blockType = GetOptionalString(block, "type");
        return blockType switch
        {
            "text" => CreateTextItemEvent(messageId, blockIdx, lineNumber, eventIdx, readAtUtc, "assistant_text", GetOptionalString(block, "text")),
            "thinking" => CreateTextItemEvent(messageId, blockIdx, lineNumber, eventIdx, readAtUtc, "thinking", GetOptionalString(block, "thinking")),
            "tool_use" => CreateToolUseEvent(block, messageId, blockIdx, lineNumber, eventIdx, readAtUtc),
            _ => null,
        };
    }

    private TranscriptItemEvent CreateTextItemEvent(
        string messageId,
        int blockIdx,
        ulong lineNumber,
        int eventIdx,
        DateTimeOffset readAtUtc,
        string kind,
        string? text) =>
        new()
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, eventIdx),
            ItemId = string.Create(CultureInfo.InvariantCulture, $"{messageId}:{blockIdx}"),
            Kind = kind,
            IsCompleted = true,
            Text = text,
        };

    private TranscriptItemEvent CreateToolUseEvent(
        JsonElement block,
        string messageId,
        int blockIdx,
        ulong lineNumber,
        int eventIdx,
        DateTimeOffset readAtUtc)
    {
        string? toolCallId = GetOptionalString(block, "id");
        string? toolName = GetOptionalString(block, "name");
        string? toolInputJson = block.TryGetProperty("input", out JsonElement input)
            ? input.GetRawText()
            : null;

        return new TranscriptItemEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, eventIdx),
            ItemId = toolCallId ?? string.Create(CultureInfo.InvariantCulture, $"{messageId}:{blockIdx}"),
            Kind = "tool_call",
            IsCompleted = true,
            ToolCallId = toolCallId,
            ToolName = toolName,
            ToolInputJson = toolInputJson,
        };
    }

    private List<AgentEvent> HandleUserFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        if (!root.TryGetProperty("message", out JsonElement message) || message.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!message.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<AgentEvent> events = [];
        int blockIdx = 0;
        foreach (JsonElement block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object &&
                string.Equals(GetOptionalString(block, "type"), "tool_result", StringComparison.Ordinal))
            {
                string? toolCallId = GetOptionalString(block, "tool_use_id");
                bool isError = GetOptionalBool(block, "is_error") ?? false;
                string text = ExtractToolResultText(block);

                if (text.Contains(YieldWaitSentinel, StringComparison.Ordinal))
                {
                    _yieldDetected = true;
                }

                string itemPrefix = toolCallId ?? string.Create(CultureInfo.InvariantCulture, $"user:{lineNumber}");
                events.Add(new TranscriptItemEvent
                {
                    SessionId = _spec.SessionId,
                    Sequence = 0,
                    JournalEpoch = _journalEpoch,
                    AgentEpoch = _spec.AgentEpoch,
                    SourceLine = lineNumber,
                    SourceTimestampUtc = readAtUtc,
                    PublishedAtUtc = readAtUtc,
                    EventId = FormatEventId(lineNumber, events.Count),
                    ItemId = string.Create(CultureInfo.InvariantCulture, $"{itemPrefix}:result:{blockIdx}"),
                    Kind = "tool_result",
                    IsCompleted = true,
                    ToolCallId = toolCallId,
                    Text = text,
                    IsError = isError,
                });
            }

            blockIdx++;
        }

        return events;
    }

    private IReadOnlyList<AgentEvent> HandleRateLimitFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        JsonElement info = root.TryGetProperty("rate_limit_info", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : root;

        string rawStatus = GetOptionalString(info, "status") ?? "allowed";
        string status = rawStatus switch
        {
            "allowed" => "allowed",
            "allowed_warning" or "warning" => "warning",
            "rejected" => "rejected",
            _ => rawStatus,
        };

        string? limitingWindow = GetOptionalString(info, "rateLimitType")
            ?? GetOptionalString(info, "rate_limit_type")
            ?? GetOptionalString(info, "limiting_window");

        double? utilization = GetOptionalDouble(info, "utilization");
        DateTimeOffset? resetsAtUtc = GetOptionalTimestampUtc(info, "resetsAt")
            ?? GetOptionalTimestampUtc(info, "resets_at");

        if (string.Equals(status, "rejected", StringComparison.Ordinal) && resetsAtUtc is not null)
        {
            _lastQuotaResetAtUtc = resetsAtUtc;
        }

        return
        [
            new QuotaObservedEvent
            {
                SessionId = _spec.SessionId,
                Sequence = 0,
                JournalEpoch = _journalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = readAtUtc,
                EventId = FormatEventId(lineNumber, 0),
                Provider = AgentProviderId.Claude,
                AccountId = _spec.AccountId ?? s_defaultAccountId,
                Status = status,
                LimitingWindow = limitingWindow,
                Utilization = utilization,
                ResetsAtUtc = resetsAtUtc,
            },
        ];
    }

    private async ValueTask<IReadOnlyList<AgentEvent>> HandleControlRequestAsync(JsonElement root, CancellationToken ct)
    {
        string? requestId = GetOptionalString(root, "request_id");
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return [];
        }

        if (!root.TryGetProperty("request", out JsonElement request) || request.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!string.Equals(GetOptionalString(request, "subtype"), "can_use_tool", StringComparison.Ordinal))
        {
            return [];
        }

        string rawToolName = GetOptionalString(request, "tool_name") ?? string.Empty;
        bool hasInput = request.TryGetProperty("input", out JsonElement inputElement);
        string inputJson = hasInput ? inputElement.GetRawText() : "{}";
        CanonicalToolKind canonicalKind = ClaudeToolClassifier.Classify(rawToolName);

        ToolPermissionRequest permissionRequest = new(requestId, rawToolName, canonicalKind, inputJson);
        ToolPermissionDecision decision = await _permissionCallback.EvaluateAsync(permissionRequest, ct).ConfigureAwait(false);
        decision = RevalidateModifiedInputAgainstDenyRules(rawToolName, decision);

        await WritePermissionResponseAsync(requestId, decision, hasInput ? inputElement : null, ct).ConfigureAwait(false);
        return [];
    }

    private ToolPermissionDecision RevalidateModifiedInputAgainstDenyRules(
        string rawToolName,
        ToolPermissionDecision decision)
    {
        if (!decision.Allowed
            || string.IsNullOrWhiteSpace(decision.ModifiedInputJson)
            || _spec.DisallowedTools.Count == 0)
        {
            return decision;
        }

        string? deniedRule = FindMatchingDisallowedRule(rawToolName, decision.ModifiedInputJson, _spec.DisallowedTools);
        return deniedRule is null
            ? decision
            : new ToolPermissionDecision(
                Allowed: false,
                Reason: $"Denied: modified input for '{rawToolName}' violates disallowed rule '{deniedRule}'.");
    }

    private static string? FindMatchingDisallowedRule(
        string rawToolName,
        string modifiedInputJson,
        IReadOnlyList<string> disallowedTools)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(modifiedInputJson);
        }
        catch (JsonException)
        {
            return "<invalid-json-updatedInput>";
        }

        using (document)
        {
            foreach (string rawRule in disallowedTools)
            {
                if (string.IsNullOrWhiteSpace(rawRule))
                {
                    continue;
                }

                string rule = rawRule.Trim();
                if (MatchesDisallowedRule(rawToolName, document.RootElement, rule))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    private static bool MatchesDisallowedRule(string rawToolName, JsonElement inputRoot, string rule)
    {
        int openParen = rule.IndexOf('(', StringComparison.Ordinal);
        if (openParen <= 0 || !rule.EndsWith(')'))
        {
            return MatchesToolNamePattern(rawToolName, rule);
        }

        string ruleTool = rule[..openParen].Trim();
        if (!MatchesToolNamePattern(rawToolName, ruleTool))
        {
            return false;
        }

        string pattern = NormalizeRulePattern(rule[(openParen + 1)..^1].Trim());
        if (pattern.Length == 0)
        {
            return true;
        }

        return MatchesInputValuesAgainstPattern(inputRoot, pattern);
    }

    private static bool MatchesToolNamePattern(string rawToolName, string rulePattern)
    {
        if (rulePattern.EndsWith('*'))
        {
            return rawToolName.StartsWith(rulePattern[..^1], StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(rawToolName, rulePattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRulePattern(string inner)
    {
        if (inner.EndsWith(":*", StringComparison.Ordinal))
        {
            return inner[..^2].TrimEnd();
        }

        return inner;
    }

    private static bool MatchesInputValuesAgainstPattern(JsonElement inputRoot, string pattern)
    {
        if (inputRoot.ValueKind == JsonValueKind.String)
        {
            return MatchesCandidateValue(inputRoot.GetString(), pattern, splitShell: true);
        }

        if (inputRoot.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (string key in s_commandInputKeys)
        {
            if (inputRoot.TryGetProperty(key, out JsonElement val) && val.ValueKind == JsonValueKind.String
                && MatchesCandidateValue(val.GetString(), pattern, splitShell: true))
            {
                return true;
            }
        }

        foreach (string key in s_pathOrUrlInputKeys)
        {
            if (inputRoot.TryGetProperty(key, out JsonElement val) && val.ValueKind == JsonValueKind.String
                && MatchesCandidateValue(val.GetString(), pattern, splitShell: false))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesCandidateValue(string? value, string pattern, bool splitShell)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (MatchesGlobOrPrefix(trimmed, pattern))
        {
            return true;
        }

        if (!splitShell)
        {
            return false;
        }

        string[] segments = trimmed.Split(s_shellSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments)
        {
            if (MatchesGlobOrPrefix(segment, pattern))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesGlobOrPrefix(string candidate, string pattern)
    {
        if (pattern.EndsWith('*'))
        {
            string prefix = pattern[..^1];
            return candidate.StartsWith(prefix, StringComparison.Ordinal)
                || string.Equals(candidate, prefix.TrimEnd(), StringComparison.Ordinal);
        }

        return candidate.Equals(pattern, StringComparison.Ordinal)
            || candidate.StartsWith(pattern + " ", StringComparison.Ordinal);
    }

    private async ValueTask WritePermissionResponseAsync(
        string requestId,
        ToolPermissionDecision decision,
        JsonElement? originalInput,
        CancellationToken ct)
    {
        ReadOnlyMemory<byte> payload = BuildJsonPayload(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "control_response");
            writer.WritePropertyName("response");
            writer.WriteStartObject();
            writer.WriteString("subtype", "success");
            writer.WriteString("request_id", requestId);
            writer.WritePropertyName("response");
            writer.WriteStartObject();

            if (decision.Allowed)
            {
                writer.WriteString("behavior", "allow");
                writer.WritePropertyName("updatedInput");
                if (!string.IsNullOrWhiteSpace(decision.ModifiedInputJson))
                {
                    writer.WriteRawValue(decision.ModifiedInputJson);
                }
                else if (originalInput is { } input)
                {
                    input.WriteTo(writer);
                }
                else
                {
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                }
            }
            else
            {
                writer.WriteString("behavior", "deny");
                writer.WriteString("message", decision.Reason ?? "Denied by runtime permission policy.");
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });

        await _stdin.WriteLineAsync(payload, ct).ConfigureAwait(false);
    }

    private static ReadOnlyMemory<byte> BuildJsonPayload(Action<Utf8JsonWriter> writeAction)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writeAction(writer);
            writer.Flush();
        }

        return buffer.WrittenMemory;
    }

    private IReadOnlyList<AgentEvent> HandleResultFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        UsageObservedEvent usageEvent = BuildUsageEvent(root, lineNumber, readAtUtc);

        TurnOutcome outcome = DetermineTurnOutcome(root);
        long durationMs = GetOptionalInt64(root, "duration_ms") ?? 0;
        string? stopReason = GetOptionalString(root, "stop_reason");
        string? structuredOutputJson = root.TryGetProperty("structured_output", out JsonElement structuredOutput) &&
            structuredOutput.ValueKind != JsonValueKind.Null
            ? structuredOutput.GetRawText()
            : null;

        DateTimeOffset? quotaReset = outcome == TurnOutcome.QuotaLimit ? _lastQuotaResetAtUtc : null;

        TurnEvent turnEvent = new()
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, 1),
            TurnId = _activeTurnId,
            IsCompleted = true,
            PromptKey = _activePromptKey,
            Outcome = outcome,
            StopReason = stopReason,
            DurationMs = durationMs,
            QuotaResetAtUtc = quotaReset,
            StructuredOutputJson = structuredOutputJson,
        };

        _inTurn = false;
        _yieldDetected = false;
        _activePromptKey = null;
        _lastQuotaResetAtUtc = null;
        _blockByteOffsets.Clear();

        return [usageEvent, turnEvent];
    }

    private UsageObservedEvent BuildUsageEvent(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        (ulong inputTokens, ulong outputTokens, ulong cacheReadTokens, ulong cacheWrite5mTokens, ulong cacheWrite1hTokens) =
            ExtractUsageTokens(root);
        (string model, ulong contextWindowTokens) = ExtractModelUsage(root);
        decimal? estimatedCostUsd = NormalizeCumulativeCostUsd(GetOptionalDecimal(root, "total_cost_usd"));

        return new UsageObservedEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, 0),
            TurnId = _activeTurnId,
            Model = model,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CacheReadTokens = cacheReadTokens,
            CacheWrite5mTokens = cacheWrite5mTokens,
            CacheWrite1hTokens = cacheWrite1hTokens,
            ContextWindowTokens = contextWindowTokens,
            EstimatedCostUsd = estimatedCostUsd,
            IsTurnTotal = true,
        };
    }

    private decimal? NormalizeCumulativeCostUsd(decimal? reportedTotalCostUsd)
    {
        if (reportedTotalCostUsd is not decimal reported)
        {
            return null;
        }

        decimal delta = reported - _lastCumulativeCostUsd;
        if (reported > _lastCumulativeCostUsd)
        {
            _lastCumulativeCostUsd = reported;
        }

        return delta > 0m ? delta : 0m;
    }

    private static (ulong Input, ulong Output, ulong CacheRead, ulong CacheWrite5m, ulong CacheWrite1h) ExtractUsageTokens(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return (0, 0, 0, 0, 0);
        }

        ulong inputTokens = GetOptionalUInt64(usage, "input_tokens") ?? 0;
        ulong outputTokens = GetOptionalUInt64(usage, "output_tokens") ?? 0;
        ulong cacheReadTokens = GetOptionalUInt64(usage, "cache_read_input_tokens") ?? 0;
        ulong cacheCreationTotal = GetOptionalUInt64(usage, "cache_creation_input_tokens") ?? 0;
        ulong cacheWrite5mTokens = 0;
        ulong cacheWrite1hTokens = 0;

        if (usage.TryGetProperty("cache_creation", out JsonElement cacheCreation) &&
            cacheCreation.ValueKind == JsonValueKind.Object)
        {
            cacheWrite5mTokens = GetOptionalUInt64(cacheCreation, "ephemeral_5m_input_tokens") ?? 0;
            cacheWrite1hTokens = GetOptionalUInt64(cacheCreation, "ephemeral_1h_input_tokens") ?? 0;
        }

        if (cacheWrite5mTokens == 0 && cacheWrite1hTokens == 0 && cacheCreationTotal > 0)
        {
            cacheWrite5mTokens = cacheCreationTotal;
        }

        return (inputTokens, outputTokens, cacheReadTokens, cacheWrite5mTokens, cacheWrite1hTokens);
    }

    private (string Model, ulong ContextWindowTokens) ExtractModelUsage(JsonElement root)
    {
        string model = _currentModel ?? _spec.Model ?? "unknown";
        ulong contextWindowTokens = 0;

        if (root.TryGetProperty("modelUsage", out JsonElement modelUsage) &&
            modelUsage.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in modelUsage.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(entry.Name))
                {
                    model = entry.Name;
                }

                if (entry.Value.ValueKind == JsonValueKind.Object)
                {
                    contextWindowTokens = GetOptionalUInt64(entry.Value, "contextWindow") ?? 0;
                }

                break;
            }
        }

        return (model, contextWindowTokens);
    }

    private TurnOutcome DetermineTurnOutcome(JsonElement root)
    {
        if (_yieldDetected)
        {
            return TurnOutcome.Yielded;
        }

        string? subtype = GetOptionalString(root, "subtype");
        string? stopReason = GetOptionalString(root, "stop_reason");
        string? terminalReason = GetOptionalString(root, "terminal_reason");
        bool isError = GetOptionalBool(root, "is_error") ?? false;

        if (string.Equals(subtype, "error_max_turns", StringComparison.Ordinal))
        {
            return TurnOutcome.MaxTurns;
        }

        if (string.Equals(subtype, "error_max_budget_usd", StringComparison.Ordinal))
        {
            return TurnOutcome.BudgetExceeded;
        }

        if (string.Equals(stopReason, "interrupted", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(subtype, "error_interrupted", StringComparison.Ordinal) ||
            (terminalReason is not null && terminalReason.StartsWith("aborted_", StringComparison.OrdinalIgnoreCase)))
        {
            return TurnOutcome.Interrupted;
        }

        if (_lastQuotaResetAtUtc is not null && isError)
        {
            return TurnOutcome.QuotaLimit;
        }

        if (isError || (subtype is not null && subtype.StartsWith("error", StringComparison.Ordinal)))
        {
            return TurnOutcome.Error;
        }

        return TurnOutcome.Success;
    }

    private static void WritePromptContent(Utf8JsonWriter writer, PromptInput prompt)
    {
        if (prompt.Blocks.Count == 1 && prompt.Blocks[0] is TextContentBlock singleText)
        {
            writer.WriteStringValue(singleText.Text);
            return;
        }

        writer.WriteStartArray();
        foreach (PromptContentBlock block in prompt.Blocks)
        {
            switch (block)
            {
                case TextContentBlock textBlock:
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", textBlock.Text);
                    writer.WriteEndObject();
                    break;

                case ImageContentBlock imageBlock:
                    writer.WriteStartObject();
                    writer.WriteString("type", "image");
                    writer.WritePropertyName("source");
                    writer.WriteStartObject();
                    writer.WriteString("type", "base64");
                    writer.WriteString("media_type", imageBlock.MediaType);
                    writer.WriteString("data", imageBlock.Base64Data);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    break;

                case EmbeddedContextBlock embeddedBlock:
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", embeddedBlock.Text);
                    writer.WriteEndObject();
                    break;

                case AudioContentBlock:
                    throw new CapabilityNotSupportedException(AgentProviderId.Claude, "audio");

                default:
                    throw new ArgumentException($"Unsupported prompt content block type '{block.GetType().Name}'.", nameof(prompt));
            }
        }

        writer.WriteEndArray();
    }

    private static string ExtractToolResultText(JsonElement toolResultBlock)
    {
        if (!toolResultBlock.TryGetProperty("content", out JsonElement content))
        {
            return string.Empty;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            StringBuilder sb = new();
            foreach (JsonElement item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    string.Equals(GetOptionalString(item, "type"), "text", StringComparison.Ordinal))
                {
                    string? text = GetOptionalString(item, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (sb.Length > 0)
                        {
                            sb.Append('\n');
                        }

                        sb.Append(text);
                    }
                }
            }

            return sb.ToString();
        }

        return content.GetRawText();
    }

    private string FormatEventId(ulong lineNumber, int index) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{_spec.SessionId}:a{_spec.AgentEpoch}:L{lineNumber}:{index}");

    private string FormatExitEventId(int index) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{_spec.SessionId}:a{_spec.AgentEpoch}:exit:{index}");

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool? GetOptionalBool(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) &&
        prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private static int? GetOptionalInt32(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt32(out int value)
            ? value
            : null;

    private static long? GetOptionalInt64(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt64(out long value)
            ? value
            : null;

    private static ulong? GetOptionalUInt64(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetUInt64(out ulong value)
            ? value
            : null;

    private static double? GetOptionalDouble(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetDouble(out double value)
            ? value
            : null;

    private static decimal? GetOptionalDecimal(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetDecimal(out decimal value)
            ? value
            : null;

    private static DateTimeOffset? GetOptionalTimestampUtc(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long unixSeconds))
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        if (prop.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(
                prop.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed))
        {
            return parsed;
        }

        return null;
    }
}
