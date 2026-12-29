using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Hosting.Processes.Execution;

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
    private static readonly SearchValues<byte> s_jsonWhitespace = SearchValues.Create(" \t\r\n"u8);
    private static readonly NullBufferWriter s_nullBufferWriter = new();

    [ThreadStatic]
    private static Utf8JsonWriter? t_jsonWriter;

    private readonly HarnessStartSpec _spec;
    private readonly ILineWriter _stdin;
    private readonly IRuntimePermissionCallback _permissionCallback;
    private readonly TimeProvider _timeProvider;
    private readonly string _journalEpoch;
    private readonly Dictionary<int, ulong> _blockByteOffsets = [];
    private readonly List<BackgroundTaskInfo> _activeBackgroundTasks = [];

    private ulong _lastLineNumber;
    private ulong _turnCounter;
    private ulong _autoTurnCounter;
    private ulong _controlRequestCounter;
    private string _vendorSessionId;
    private string _activeTurnId = "turn-0";
    private string? _autonomousTurnId;
    private (int BlockIndex, string ItemId) _cachedBlockItem = (-1, string.Empty);
    private string? _activePromptKey;
    private string? _currentModel;
    private DateTimeOffset? _lastQuotaResetAtUtc;
    private decimal _lastCumulativeCostUsd;
    private long _lastCumulativeDurationApiMs;
    private bool _initEmitted;
    private bool _hasDurationApiBaseline;
    private bool _inTurn;
    private bool _isAutonomousTurnActive;
    private bool _sawBackgroundTaskActivity;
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
    public bool IsQuiet => !_inTurn && !_isAutonomousTurnActive && _activeBackgroundTasks.Count == 0;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct = default)
    {
        if (lineNumber <= _lastLineNumber)
        {
            return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
        }

        _lastLineNumber = lineNumber;

        if (IsWhitespaceOnly(line.Span))
        {
            return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
        }

        if (!(_sawBackgroundTaskActivity && _activePromptKey is null && !_isAutonomousTurnActive)
            && TryParseStreamEventFast(line.Span, lineNumber, readAtUtc, out IReadOnlyList<AgentEvent>? fastEvents))
        {
            return ValueTask.FromResult(fastEvents);
        }

        return ParseFrameSlowAsync(lineNumber, line, readAtUtc, ct);
    }

    private async ValueTask<IReadOnlyList<AgentEvent>> ParseFrameSlowAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct)
    {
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

            string? frameType = GetOptionalString(root, "type"u8);
            return frameType switch
            {
                "system" => HandleSystemFrame(root, lineNumber, readAtUtc),
                "command_lifecycle" => HandleCommandLifecycleFrame(root, lineNumber, readAtUtc),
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

    private bool TryParseStreamEventFast(
        ReadOnlySpan<byte> utf8Line,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        out IReadOnlyList<AgentEvent> events)
    {
        events = [];
        try
        {
            Utf8JsonReader reader = new(utf8Line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            ParsedStreamEvent parsed = default;
            if (!TryReadStreamEventRoot(ref reader, ref parsed) || !parsed.IsStreamEvent || reader.Read())
            {
                return false;
            }

            events = MaterializeStreamEvent(ref parsed, lineNumber, readAtUtc);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadStreamEventRoot(ref Utf8JsonReader reader, ref ParsedStreamEvent parsed)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (reader.ValueTextEquals("type"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("stream_event"u8))
                {
                    return false;
                }

                parsed.IsStreamEvent = true;
            }
            else if (reader.ValueTextEquals("parent_tool_use_id"u8))
            {
                if (!TryReadOptionalString(ref reader, out parsed.ParentToolUseId))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("event"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                parsed.HasValidEventObject = true;
                if (!TryReadStreamEventObject(ref reader, ref parsed))
                {
                    return false;
                }
            }
            else if (!SkipPropertyValue(ref reader))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadStreamEventObject(ref Utf8JsonReader reader, ref ParsedStreamEvent parsed)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (!TryReadStreamEventProperty(ref reader, ref parsed))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadStreamEventProperty(ref Utf8JsonReader reader, ref ParsedStreamEvent parsed)
    {
        if (reader.ValueTextEquals("type"u8))
        {
            return TryReadStreamEventKind(ref reader, out parsed.EventKind);
        }

        if (reader.ValueTextEquals("index"u8))
        {
            return TryReadBlockIndex(ref reader, out parsed.BlockIndex);
        }

        if (reader.ValueTextEquals("content_block"u8))
        {
            if (!reader.Read())
            {
                return false;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return true;
            }

            parsed.HasValidContentBlock = true;
            return TryReadContentBlockObject(ref reader, ref parsed);
        }

        if (reader.ValueTextEquals("delta"u8))
        {
            if (!reader.Read())
            {
                return false;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return true;
            }

            parsed.HasValidDeltaObject = true;
            return TryReadDeltaObject(ref reader, ref parsed);
        }

        return SkipPropertyValue(ref reader);
    }

    private static bool TryReadBlockIndex(ref Utf8JsonReader reader, out int blockIndex)
    {
        blockIndex = 0;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int parsedIndex))
        {
            blockIndex = parsedIndex;
        }
        else
        {
            reader.Skip();
        }

        return true;
    }

    private static bool TryReadStreamEventKind(ref Utf8JsonReader reader, out StreamEventKind kind)
    {
        kind = StreamEventKind.Other;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return true;
        }

        if (reader.ValueTextEquals("content_block_delta"u8))
        {
            kind = StreamEventKind.ContentBlockDelta;
        }
        else if (reader.ValueTextEquals("content_block_start"u8))
        {
            kind = StreamEventKind.ContentBlockStart;
        }

        return true;
    }

    private static bool TryReadDeltaObject(ref Utf8JsonReader reader, ref ParsedStreamEvent parsed)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (reader.ValueTextEquals("type"u8))
            {
                if (!TryReadDeltaKind(ref reader, out parsed.DeltaKind))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("text"u8))
            {
                if (!TryReadDeltaField(ref reader, out parsed.TextValue, out parsed.TextUtf8Len))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("thinking"u8))
            {
                if (!TryReadDeltaField(ref reader, out parsed.ThinkingValue, out parsed.ThinkingUtf8Len))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("partial_json"u8))
            {
                if (!TryReadDeltaField(ref reader, out parsed.PartialJsonValue, out parsed.PartialJsonUtf8Len))
                {
                    return false;
                }
            }
            else if (!SkipPropertyValue(ref reader))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadDeltaKind(ref Utf8JsonReader reader, out DeltaKind kind)
    {
        kind = DeltaKind.Other;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return true;
        }

        if (reader.ValueTextEquals("text_delta"u8))
        {
            kind = DeltaKind.TextDelta;
        }
        else if (reader.ValueTextEquals("thinking_delta"u8))
        {
            kind = DeltaKind.ThinkingDelta;
        }
        else if (reader.ValueTextEquals("input_json_delta"u8))
        {
            kind = DeltaKind.InputJsonDelta;
        }

        return true;
    }

    private static bool TryReadDeltaField(ref Utf8JsonReader reader, out string? value, out int utf8Length)
    {
        value = null;
        utf8Length = -1;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            utf8Length = !reader.ValueIsEscaped && !reader.HasValueSequence ? reader.ValueSpan.Length : -1;
            value = reader.GetString();
            return true;
        }

        reader.Skip();
        return true;
    }

    private static bool TryReadContentBlockObject(ref Utf8JsonReader reader, ref ParsedStreamEvent parsed)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (reader.ValueTextEquals("type"u8))
            {
                if (!TryReadContentBlockKind(ref reader, out parsed.ContentBlockKind, out parsed.ContentBlockType))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("id"u8))
            {
                if (!TryReadOptionalString(ref reader, out parsed.ContentBlockId))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!TryReadOptionalString(ref reader, out parsed.ContentBlockName))
                {
                    return false;
                }
            }
            else if (!SkipPropertyValue(ref reader))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadContentBlockKind(ref Utf8JsonReader reader, out ContentBlockKind kind, out string? rawType)
    {
        kind = ContentBlockKind.Other;
        rawType = null;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return true;
        }

        if (reader.ValueTextEquals("tool_use"u8))
        {
            kind = ContentBlockKind.ToolUse;
        }
        else if (reader.ValueTextEquals("thinking"u8))
        {
            kind = ContentBlockKind.Thinking;
        }
        else if (reader.ValueTextEquals("text"u8))
        {
            kind = ContentBlockKind.Text;
        }
        else
        {
            rawType = reader.GetString();
        }

        return true;
    }

    private static bool TryReadOptionalString(ref Utf8JsonReader reader, out string? value)
    {
        value = null;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            value = reader.GetString();
            return true;
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return true;
        }

        reader.Skip();
        return true;
    }

    private static bool SkipPropertyValue(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return false;
        }

        reader.Skip();
        return true;
    }

    private IReadOnlyList<AgentEvent> MaterializeStreamEvent(
        ref ParsedStreamEvent parsed,
        ulong lineNumber,
        DateTimeOffset readAtUtc)
    {
        if (!parsed.HasValidEventObject || parsed.EventKind is StreamEventKind.None or StreamEventKind.Other)
        {
            return [];
        }

        if (parsed.EventKind == StreamEventKind.ContentBlockStart)
        {
            return MaterializeContentBlockStart(ref parsed, lineNumber, readAtUtc);
        }

        if (!parsed.HasValidDeltaObject)
        {
            return [];
        }

        return MaterializeContentBlockDelta(ref parsed, lineNumber, readAtUtc);
    }

    private IReadOnlyList<AgentEvent> MaterializeContentBlockStart(
        ref ParsedStreamEvent parsed,
        ulong lineNumber,
        DateTimeOffset readAtUtc)
    {
        _blockByteOffsets[parsed.BlockIndex] = 0;
        if (!parsed.HasValidContentBlock)
        {
            return [];
        }

        ContentBlockKind blockKind = parsed.ContentBlockKind == ContentBlockKind.None
            ? ContentBlockKind.Other
            : parsed.ContentBlockKind;

        TranscriptItemEvent? startItem = CreateContentBlockStartEvent(
            parsed.BlockIndex,
            blockKind,
            parsed.ContentBlockType,
            parsed.ContentBlockId,
            parsed.ContentBlockName,
            parsed.ParentToolUseId,
            lineNumber,
            readAtUtc);
        return startItem is not null ? [startItem] : [];
    }

    private IReadOnlyList<AgentEvent> MaterializeContentBlockDelta(
        ref ParsedStreamEvent parsed,
        ulong lineNumber,
        DateTimeOffset readAtUtc)
    {
        (string? deltaText, int deltaUtf8Len, ContentDeltaKind contentDeltaKind) = parsed.DeltaKind switch
        {
            DeltaKind.TextDelta => (parsed.TextValue, parsed.TextUtf8Len, ContentDeltaKind.Text),
            DeltaKind.ThinkingDelta => (parsed.ThinkingValue, parsed.ThinkingUtf8Len, ContentDeltaKind.Thinking),
            DeltaKind.InputJsonDelta => (parsed.PartialJsonValue, parsed.PartialJsonUtf8Len, ContentDeltaKind.ToolInputJson),
            _ => (parsed.TextValue, parsed.TextUtf8Len, ContentDeltaKind.Text),
        };

        if (string.IsNullOrEmpty(deltaText))
        {
            return [];
        }

        int byteLength = deltaUtf8Len >= 0 ? deltaUtf8Len : Encoding.UTF8.GetByteCount(deltaText);
        ref ulong offsetRef = ref CollectionsMarshal.GetValueRefOrAddDefault(_blockByteOffsets, parsed.BlockIndex, out _);
        ulong byteOffset = offsetRef;
        offsetRef = byteOffset + (ulong)byteLength;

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
                ItemId = GetBlockItemId(parsed.BlockIndex),
                ByteOffset = byteOffset,
                DeltaText = deltaText,
                Kind = contentDeltaKind,
                ParentToolUseId = parsed.ParentToolUseId,
            },
        ];
    }

    private struct ParsedStreamEvent
    {
        public bool IsStreamEvent;
        public bool HasValidEventObject;
        public StreamEventKind EventKind;
        public int BlockIndex;
        public string? ParentToolUseId;
        public bool HasValidContentBlock;
        public ContentBlockKind ContentBlockKind;
        public string? ContentBlockType;
        public string? ContentBlockId;
        public string? ContentBlockName;
        public bool HasValidDeltaObject;
        public DeltaKind DeltaKind;
        public string? TextValue;
        public int TextUtf8Len;
        public string? ThinkingValue;
        public int ThinkingUtf8Len;
        public string? PartialJsonValue;
        public int PartialJsonUtf8Len;
    }

    private enum StreamEventKind
    {
        None = 0,
        ContentBlockStart = 1,
        ContentBlockDelta = 2,
        Other = 3,
    }

    private enum ContentBlockKind
    {
        None = 0,
        Text = 1,
        Thinking = 2,
        ToolUse = 3,
        Other = 4,
    }

    private enum DeltaKind
    {
        None = 0,
        TextDelta = 1,
        ThinkingDelta = 2,
        InputJsonDelta = 3,
        Other = 4,
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo)
    {
        ArgumentNullException.ThrowIfNull(exitInfo);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        bool wasInTurn = _inTurn;
        bool wasAutonomousTurn = _isAutonomousTurnActive;
        string? autonomousTurnId = _autonomousTurnId;
        _inTurn = false;
        _isAutonomousTurnActive = false;
        _autonomousTurnId = null;
        _activeBackgroundTasks.Clear();
        _yieldDetected = false;
        _blockByteOffsets.Clear();
        _cachedBlockItem = (-1, string.Empty);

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

        if (wasAutonomousTurn)
        {
            events.Add(CreateExitTurnEvent(
                autonomousTurnId ?? NextAutonomousTurnId(),
                TurnOrigin.Autonomous,
                promptKey: null,
                exitInfo.Reason,
                now,
                events.Count));
        }

        if (wasInTurn)
        {
            events.Add(CreateExitTurnEvent(
                _activeTurnId,
                TurnOrigin.User,
                _activePromptKey,
                exitInfo.Reason,
                now,
                events.Count));
            _activePromptKey = null;
        }

        return events;
    }

    private TurnEvent CreateExitTurnEvent(
        string turnId,
        TurnOrigin origin,
        string? promptKey,
        ProcessExitReason reason,
        DateTimeOffset now,
        int eventIndex) =>
        new()
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = _lastLineNumber,
            SourceTimestampUtc = now,
            PublishedAtUtc = now,
            EventId = FormatExitEventId(eventIndex),
            TurnId = turnId,
            IsCompleted = true,
            Origin = origin,
            PromptKey = promptKey,
            Outcome = TurnOutcome.ProcessExit,
            StopReason = reason.ToString(),
        };

    /// <inheritdoc />
    public ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sendKey);

        _turnCounter++;
        _activeTurnId = string.Create(CultureInfo.InvariantCulture, $"turn-{_turnCounter}");
        _cachedBlockItem = (-1, string.Empty);
        _activePromptKey = sendKey;
        _inTurn = true;
        _yieldDetected = false;
        _lastQuotaResetAtUtc = null;
        _blockByteOffsets.Clear();

        return WriteJsonLineAsync(
            (prompt, sendKey),
            static (writer, state) =>
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, "user"u8);
                writer.WriteString("uuid"u8, state.sendKey);
                writer.WritePropertyName("message"u8);
                writer.WriteStartObject();
                writer.WriteString("role"u8, "user"u8);
                writer.WritePropertyName("content"u8);
                WritePromptContent(writer, state.prompt);
                writer.WriteEndObject();
                writer.WriteEndObject();
            },
            ct);
    }

    /// <inheritdoc />
    public ValueTask CancelTurnAsync(CancellationToken ct = default)
    {
        _controlRequestCounter++;
        string requestId = string.Create(CultureInfo.InvariantCulture, $"interrupt-{_controlRequestCounter}");

        return WriteJsonLineAsync(
            requestId,
            static (writer, reqId) =>
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, "control_request"u8);
                writer.WriteString("request_id"u8, reqId);
                writer.WritePropertyName("request"u8);
                writer.WriteStartObject();
                writer.WriteString("subtype"u8, "interrupt"u8);
                writer.WriteEndObject();
                writer.WriteEndObject();
            },
            ct);
    }

    /// <inheritdoc />
    public ValueTask CloseAsync(CancellationToken ct = default)
    {
        _inTurn = false;
        _isAutonomousTurnActive = false;
        _autonomousTurnId = null;
        _activeBackgroundTasks.Clear();
        _yieldDetected = false;
        _blockByteOffsets.Clear();
        _cachedBlockItem = (-1, string.Empty);
        return ValueTask.CompletedTask;
    }

    internal ValueTask SendInitializeAsync(CancellationToken ct = default)
    {
        return WriteJsonLineAsync(
            InitRequestId,
            static (writer, reqId) =>
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, "control_request"u8);
                writer.WriteString("request_id"u8, reqId);
                writer.WritePropertyName("request"u8);
                writer.WriteStartObject();
                writer.WriteString("subtype"u8, "initialize"u8);
                writer.WriteEndObject();
                writer.WriteEndObject();
            },
            ct);
    }

    private IReadOnlyList<AgentEvent> HandleCommandLifecycleFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        string? state = GetOptionalString(root, "state"u8);
        if (!string.Equals(state, "cancelled", StringComparison.Ordinal))
        {
            return [];
        }

        string? commandUuid = GetOptionalString(root, "command_uuid"u8);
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
                Level = "info",
                Code = "claude.command_cancelled",
                Message = string.IsNullOrWhiteSpace(commandUuid)
                    ? "Claude command cancelled."
                    : $"Claude command cancelled: {commandUuid}",
                DataJson = root.GetRawText(),
            },
        ];
    }

    private IReadOnlyList<AgentEvent> HandleSystemFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        string? subtype = GetOptionalString(root, "subtype"u8);
        if (string.Equals(subtype, "background_tasks_changed", StringComparison.Ordinal))
        {
            return HandleBackgroundTasksChangedFrame(root, lineNumber, readAtUtc);
        }

        if (subtype is "task_started" or "task_progress" or "task_updated" or "task_notification")
        {
            if (GetOptionalBool(root, "is_backgrounded"u8) == true)
            {
                _sawBackgroundTaskActivity = true;
            }

            return [CreateSystemNoticeEvent(root, subtype, lineNumber, readAtUtc)];
        }

        if (subtype is "hook_started" or "hook_progress" or "hook_response" or "model_refusal_fallback" or "model_refusal_no_fallback")
        {
            return [CreateSystemNoticeEvent(root, subtype, lineNumber, readAtUtc)];
        }

        if (!string.Equals(subtype, "init", StringComparison.Ordinal))
        {
            return [];
        }

        return HandleSystemInitFrame(root, lineNumber, readAtUtc);
    }

    private IReadOnlyList<AgentEvent> HandleBackgroundTasksChangedFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        List<BackgroundTaskInfo> snapshot = [];
        if (root.TryGetProperty("tasks"u8, out JsonElement tasksElement) && tasksElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement task in tasksElement.EnumerateArray())
            {
                if (task.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? taskId = GetOptionalString(task, "task_id"u8);
                if (string.IsNullOrWhiteSpace(taskId))
                {
                    continue;
                }

                snapshot.Add(new BackgroundTaskInfo
                {
                    TaskId = taskId,
                    Status = BackgroundTaskStatus.Running,
                    Kind = GetOptionalString(task, "task_type"u8),
                    Description = GetOptionalString(task, "description"u8),
                    ToolUseId = GetOptionalString(task, "tool_use_id"u8),
                    StartedAtUtc = GetOptionalUnixMsTimestampUtc(task, "start_time"u8),
                });
            }
        }

        _activeBackgroundTasks.Clear();
        _activeBackgroundTasks.AddRange(snapshot);
        if (snapshot.Count > 0)
        {
            _sawBackgroundTaskActivity = true;
        }

        return
        [
            new BackgroundTasksChangedEvent
            {
                SessionId = _spec.SessionId,
                Sequence = 0,
                JournalEpoch = _journalEpoch,
                AgentEpoch = _spec.AgentEpoch,
                SourceLine = lineNumber,
                SourceTimestampUtc = readAtUtc,
                PublishedAtUtc = readAtUtc,
                EventId = FormatEventId(lineNumber, 0),
                ActiveTasks = snapshot,
            },
        ];
    }

    private IReadOnlyList<AgentEvent> HandleSystemInitFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        string? sessionId = GetOptionalString(root, "session_id"u8);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _vendorSessionId = sessionId;
        }

        string? model = GetOptionalString(root, "model"u8);
        if (!string.IsNullOrWhiteSpace(model))
        {
            _currentModel = model;
        }

        if (!_initEmitted)
        {
            _initEmitted = true;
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
                    AgentVersion = GetOptionalString(root, "claude_code_version"u8),
                },
            ];
        }

        if (_activePromptKey is null && !HasNonEmptyStringArray(root, "user_message_uuids"u8) && !_isAutonomousTurnActive)
        {
            return [StartAutonomousTurn(lineNumber, readAtUtc)];
        }

        return [];
    }

    private string NextAutonomousTurnId() =>
        string.Create(CultureInfo.InvariantCulture, $"auto-turn-{++_autoTurnCounter}");

    private TurnEvent StartAutonomousTurn(ulong lineNumber, DateTimeOffset readAtUtc)
    {
        _autonomousTurnId = NextAutonomousTurnId();
        _isAutonomousTurnActive = true;
        _blockByteOffsets.Clear();
        _cachedBlockItem = (-1, string.Empty);

        return new TurnEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, 0),
            TurnId = _autonomousTurnId,
            IsCompleted = false,
            PromptKey = null,
            Origin = TurnOrigin.Autonomous,
        };
    }

    private bool ShouldStartAutonomousTurnLazily(JsonElement root) =>
        _sawBackgroundTaskActivity
        && _activePromptKey is null
        && !_isAutonomousTurnActive
        && string.IsNullOrEmpty(GetOptionalString(root, "user_message_uuid"u8));

    private NoticeEvent CreateSystemNoticeEvent(JsonElement root, string subtype, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        string level = subtype.StartsWith("model_refusal", StringComparison.Ordinal) ? "warning" : "info";
        string message = subtype.StartsWith("model_refusal", StringComparison.Ordinal)
            ? $"Claude refusal event: {subtype}"
            : subtype.StartsWith("task_", StringComparison.Ordinal)
                ? $"Claude task event: {subtype}"
                : $"Claude hook event: {subtype}";

        return new NoticeEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, 0),
            Level = level,
            Code = $"claude.{subtype}",
            Message = message,
            DataJson = root.GetRawText(),
        };
    }

    private IReadOnlyList<AgentEvent> HandleStreamEvent(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        if (!root.TryGetProperty("event"u8, out JsonElement eventElement) || eventElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        TurnEvent? lazyTurnStart = ShouldStartAutonomousTurnLazily(root)
            ? StartAutonomousTurn(lineNumber, readAtUtc)
            : null;
        int eventIndex = lazyTurnStart is not null ? 1 : 0;

        string? eventType = GetOptionalString(eventElement, "type"u8);
        int blockIndex = GetOptionalInt32(eventElement, "index"u8) ?? 0;
        string? parentToolUseId = GetOptionalString(root, "parent_tool_use_id"u8);

        AgentEvent? payload = string.Equals(eventType, "content_block_start", StringComparison.Ordinal)
            ? HandleContentBlockStart(eventElement, blockIndex, parentToolUseId, lineNumber, readAtUtc, eventIndex)
            : BuildContentBlockDeltaEvent(eventElement, blockIndex, parentToolUseId, lineNumber, readAtUtc, eventIndex);

        if (lazyTurnStart is not null)
        {
            return payload is not null ? [lazyTurnStart, payload] : [lazyTurnStart];
        }

        return payload is not null ? [payload] : [];
    }

    private ContentDeltaEvent? BuildContentBlockDeltaEvent(
        JsonElement eventElement,
        int blockIndex,
        string? parentToolUseId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex)
    {
        string? eventType = GetOptionalString(eventElement, "type"u8);
        if (!string.Equals(eventType, "content_block_delta", StringComparison.Ordinal)
            || !eventElement.TryGetProperty("delta"u8, out JsonElement deltaElement)
            || deltaElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        (string? deltaText, ContentDeltaKind contentDeltaKind) = ExtractDelta(deltaElement);
        if (string.IsNullOrEmpty(deltaText))
        {
            return null;
        }

        ref ulong offsetRef = ref CollectionsMarshal.GetValueRefOrAddDefault(_blockByteOffsets, blockIndex, out _);
        ulong byteOffset = offsetRef;
        offsetRef = byteOffset + (ulong)Encoding.UTF8.GetByteCount(deltaText);

        return new ContentDeltaEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, eventIndex),
            ItemId = GetBlockItemId(blockIndex),
            ByteOffset = byteOffset,
            DeltaText = deltaText,
            Kind = contentDeltaKind,
            ParentToolUseId = parentToolUseId,
        };
    }

    private TranscriptItemEvent? HandleContentBlockStart(
        JsonElement eventElement,
        int blockIndex,
        string? parentToolUseId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex)
    {
        _blockByteOffsets[blockIndex] = 0;
        if (!eventElement.TryGetProperty("content_block"u8, out JsonElement contentBlock)
            || contentBlock.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? rawBlockType = GetOptionalString(contentBlock, "type"u8);
        ContentBlockKind blockKind = rawBlockType switch
        {
            "tool_use" => ContentBlockKind.ToolUse,
            "thinking" => ContentBlockKind.Thinking,
            "text" => ContentBlockKind.Text,
            _ => ContentBlockKind.Other,
        };

        return CreateContentBlockStartEvent(
            blockIndex,
            blockKind,
            rawBlockType,
            GetOptionalString(contentBlock, "id"u8),
            GetOptionalString(contentBlock, "name"u8),
            parentToolUseId,
            lineNumber,
            readAtUtc,
            eventIndex);
    }

    private TranscriptItemEvent? CreateContentBlockStartEvent(
        int blockIndex,
        ContentBlockKind blockKind,
        string? rawBlockType,
        string? toolUseId,
        string? toolName,
        string? parentToolUseId,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        int eventIndex = 0)
    {
        (string kind, string itemId, string? callId, string? name)? fields = blockKind switch
        {
            ContentBlockKind.ToolUse => (
                "tool_call",
                !string.IsNullOrEmpty(toolUseId) ? $"tool_call:{toolUseId}" : GetBlockItemId(blockIndex),
                toolUseId,
                toolName),
            ContentBlockKind.Thinking => ("thinking", GetBlockItemId(blockIndex), null, null),
            ContentBlockKind.Text => ("assistant_text", GetBlockItemId(blockIndex), null, null),
            ContentBlockKind.Other => (
                !string.IsNullOrWhiteSpace(rawBlockType) ? rawBlockType : "other",
                GetBlockItemId(blockIndex),
                toolUseId,
                toolName),
            _ => null,
        };

        if (fields is not { } f)
        {
            return null;
        }

        return new TranscriptItemEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, eventIndex),
            ItemId = f.itemId,
            Kind = f.kind,
            IsCompleted = false,
            ToolCallId = f.callId,
            ToolName = f.name,
            BlockIndex = blockIndex,
            ParentToolUseId = parentToolUseId,
        };
    }

    private string GetBlockItemId(int blockIndex)
    {
        if (_cachedBlockItem.BlockIndex == blockIndex)
        {
            return _cachedBlockItem.ItemId;
        }

        string turnId = _isAutonomousTurnActive && _autonomousTurnId is not null ? _autonomousTurnId : _activeTurnId;
        string itemId = string.Create(CultureInfo.InvariantCulture, $"{turnId}:block:{blockIndex}");
        _cachedBlockItem = (blockIndex, itemId);
        return itemId;
    }

    private static (string? Text, ContentDeltaKind Kind) ExtractDelta(JsonElement deltaElement)
    {
        string? deltaType = GetOptionalString(deltaElement, "type"u8);
        return deltaType switch
        {
            "text_delta" => (GetOptionalString(deltaElement, "text"u8), ContentDeltaKind.Text),
            "thinking_delta" => (GetOptionalString(deltaElement, "thinking"u8), ContentDeltaKind.Thinking),
            "input_json_delta" => (GetOptionalString(deltaElement, "partial_json"u8), ContentDeltaKind.ToolInputJson),
            _ => (GetOptionalString(deltaElement, "text"u8), ContentDeltaKind.Text),
        };
    }

    private List<AgentEvent> HandleAssistantFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        if (!root.TryGetProperty("message"u8, out JsonElement message) || message.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        string? parentToolUseId = GetOptionalString(root, "parent_tool_use_id"u8);
        string? model = GetOptionalString(message, "model"u8);
        if (parentToolUseId is null && !string.IsNullOrWhiteSpace(model))
        {
            _currentModel = model;
        }

        if (!message.TryGetProperty("content"u8, out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<AgentEvent> events = [];
        if (ShouldStartAutonomousTurnLazily(root))
        {
            events.Add(StartAutonomousTurn(lineNumber, readAtUtc));
        }

        if (!_isAutonomousTurnActive)
        {
            _inTurn = true;
        }

        string messageId = GetOptionalString(message, "id"u8)
            ?? string.Create(CultureInfo.InvariantCulture, $"assistant:{lineNumber}");

        int blockIdx = 0;
        foreach (JsonElement block in content.EnumerateArray())
        {
            TranscriptItemEvent? item = CreateAssistantBlockEvent(block, messageId, blockIdx, lineNumber, events.Count, readAtUtc, parentToolUseId);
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
        DateTimeOffset readAtUtc,
        string? parentToolUseId)
    {
        if (block.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? blockType = GetOptionalString(block, "type"u8);
        return blockType switch
        {
            "text" => CreateTextItemEvent(messageId, blockIdx, lineNumber, eventIdx, readAtUtc, "assistant_text", GetOptionalString(block, "text"u8), parentToolUseId),
            "thinking" => CreateTextItemEvent(messageId, blockIdx, lineNumber, eventIdx, readAtUtc, "thinking", GetOptionalString(block, "thinking"u8), parentToolUseId),
            "tool_use" => CreateToolUseEvent(block, messageId, blockIdx, lineNumber, eventIdx, readAtUtc, parentToolUseId),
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
        string? text,
        string? parentToolUseId) =>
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
            ParentToolUseId = parentToolUseId,
        };

    private TranscriptItemEvent CreateToolUseEvent(
        JsonElement block,
        string messageId,
        int blockIdx,
        ulong lineNumber,
        int eventIdx,
        DateTimeOffset readAtUtc,
        string? parentToolUseId)
    {
        string? toolCallId = GetOptionalString(block, "id"u8);
        string? toolName = GetOptionalString(block, "name"u8);
        string? toolInputJson = block.TryGetProperty("input"u8, out JsonElement input)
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
            ParentToolUseId = parentToolUseId,
        };
    }

    private List<AgentEvent> HandleUserFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        if (!root.TryGetProperty("message"u8, out JsonElement message) || message.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!message.TryGetProperty("content"u8, out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        string? parentToolUseId = GetOptionalString(root, "parent_tool_use_id"u8);
        List<AgentEvent> events = [];
        int blockIdx = 0;
        foreach (JsonElement block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(GetOptionalString(block, "type"u8), "tool_result", StringComparison.Ordinal))
            {
                string? toolCallId = GetOptionalString(block, "tool_use_id"u8);
                bool isError = GetOptionalBool(block, "is_error"u8) ?? false;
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
                    ParentToolUseId = parentToolUseId,
                });
            }

            blockIdx++;
        }

        return events;
    }

    private IReadOnlyList<AgentEvent> HandleRateLimitFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        JsonElement info = root.TryGetProperty("rate_limit_info"u8, out JsonElement nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : root;

        string rawStatus = GetOptionalString(info, "status"u8) ?? "allowed";
        string status = rawStatus switch
        {
            "allowed" => "allowed",
            "allowed_warning" or "warning" => "warning",
            "rejected" => "rejected",
            _ => rawStatus,
        };

        string? limitingWindow = GetOptionalString(info, "rateLimitType"u8)
            ?? GetOptionalString(info, "rate_limit_type"u8)
            ?? GetOptionalString(info, "limiting_window"u8);

        double? utilization = GetOptionalDouble(info, "utilization"u8);
        DateTimeOffset? resetsAtUtc = GetOptionalTimestampUtc(info, "resetsAt"u8)
            ?? GetOptionalTimestampUtc(info, "resets_at"u8);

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
        string? requestId = GetOptionalString(root, "request_id"u8);
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return [];
        }

        if (!root.TryGetProperty("request"u8, out JsonElement request) || request.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!string.Equals(GetOptionalString(request, "subtype"u8), "can_use_tool", StringComparison.Ordinal))
        {
            return [];
        }

        string rawToolName = GetOptionalString(request, "tool_name"u8) ?? string.Empty;
        bool hasInput = request.TryGetProperty("input"u8, out JsonElement inputElement);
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

        string? deniedRule = ClaudeDisallowedRuleMatcher.FindMatchingRule(rawToolName, decision.ModifiedInputJson, _spec.DisallowedTools);
        return deniedRule is null
            ? decision
            : new ToolPermissionDecision(
                Allowed: false,
                Reason: $"Denied: modified input for '{rawToolName}' violates disallowed rule '{deniedRule}'.");
    }

    private ValueTask WritePermissionResponseAsync(
        string requestId,
        ToolPermissionDecision decision,
        JsonElement? originalInput,
        CancellationToken ct)
    {
        return WriteJsonLineAsync(
            (requestId, decision, originalInput),
            static (writer, state) =>
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, "control_response"u8);
                writer.WritePropertyName("response"u8);
                writer.WriteStartObject();
                writer.WriteString("subtype"u8, "success"u8);
                writer.WriteString("request_id"u8, state.requestId);
                writer.WritePropertyName("response"u8);
                writer.WriteStartObject();

                if (state.decision.Allowed)
                {
                    writer.WriteString("behavior"u8, "allow"u8);
                    writer.WritePropertyName("updatedInput"u8);
                    if (!string.IsNullOrWhiteSpace(state.decision.ModifiedInputJson))
                    {
                        writer.WriteRawValue(state.decision.ModifiedInputJson);
                    }
                    else if (state.originalInput is { } input)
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
                    writer.WriteString("behavior"u8, "deny"u8);
                    writer.WriteString("message"u8, state.decision.Reason ?? "Denied by runtime permission policy.");
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            },
            ct);
    }

    private async ValueTask WriteJsonLineAsync<TState>(
        TState state,
        Action<Utf8JsonWriter, TState> writeAction,
        CancellationToken ct)
    {
        using PooledBufferWriter buffer = new(256);
        WriteJsonPayload(buffer, state, writeAction);
        await _stdin.WriteLineAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    private static void WriteJsonPayload<TState>(
        PooledBufferWriter buffer,
        TState state,
        Action<Utf8JsonWriter, TState> writeAction)
    {
        Utf8JsonWriter writer = t_jsonWriter ??= new Utf8JsonWriter(buffer);
        try
        {
            writer.Reset(buffer);
            writeAction(writer, state);
            writer.Flush();
        }
        finally
        {
            writer.Reset(s_nullBufferWriter);
        }
    }

    private sealed class NullBufferWriter : IBufferWriter<byte>
    {
        public void Advance(int count)
        {
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => Memory<byte>.Empty;

        public Span<byte> GetSpan(int sizeHint = 0) => Span<byte>.Empty;
    }

    private IReadOnlyList<AgentEvent> HandleResultFrame(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc)
    {
        string? subtype = GetOptionalString(root, "subtype"u8);
        bool hasOrigin = root.TryGetProperty("origin"u8, out JsonElement originElement)
            && originElement.ValueKind == JsonValueKind.Object;
        string? userMessageUuid = GetOptionalString(root, "user_message_uuid"u8);
        bool isAutonomous = hasOrigin
            || (_isAutonomousTurnActive
                && (string.IsNullOrEmpty(userMessageUuid)
                    || !string.Equals(userMessageUuid, _activePromptKey, StringComparison.Ordinal)))
            || (_activePromptKey is not null
                && !string.IsNullOrEmpty(userMessageUuid)
                && !string.Equals(userMessageUuid, _activePromptKey, StringComparison.Ordinal));

        string turnId = isAutonomous
            ? (_autonomousTurnId ?? NextAutonomousTurnId())
            : _activeTurnId;
        TurnOrigin origin = isAutonomous ? TurnOrigin.Autonomous : TurnOrigin.User;
        string? promptKey = isAutonomous ? null : _activePromptKey;

        UsageObservedEvent usageEvent = BuildUsageEvent(root, lineNumber, readAtUtc, turnId);
        TurnEvent turnEvent = BuildResultTurnEvent(root, lineNumber, readAtUtc, turnId, origin, promptKey, usageEvent, subtype);

        if (isAutonomous)
        {
            _isAutonomousTurnActive = false;
            _autonomousTurnId = null;
        }
        else
        {
            _inTurn = false;
            _yieldDetected = false;
            _activePromptKey = null;
            _lastQuotaResetAtUtc = null;
        }

        _blockByteOffsets.Clear();
        _cachedBlockItem = (-1, string.Empty);

        return [usageEvent, turnEvent];
    }

    private TurnEvent BuildResultTurnEvent(
        JsonElement root,
        ulong lineNumber,
        DateTimeOffset readAtUtc,
        string turnId,
        TurnOrigin origin,
        string? promptKey,
        UsageObservedEvent usageEvent,
        string? subtype)
    {
        TurnOutcome outcome = DetermineTurnOutcome(root, checkYield: origin == TurnOrigin.User);
        long durationMs = GetOptionalInt64(root, "duration_ms"u8) ?? 0;
        string? stopReason = GetOptionalString(root, "stop_reason"u8);
        string? structuredOutputJson = root.TryGetProperty("structured_output"u8, out JsonElement structuredOutput)
            && structuredOutput.ValueKind != JsonValueKind.Null
            ? structuredOutput.GetRawText()
            : null;
        DateTimeOffset? quotaReset = outcome == TurnOutcome.QuotaLimit ? _lastQuotaResetAtUtc : null;

        return new TurnEvent
        {
            SessionId = _spec.SessionId,
            Sequence = 0,
            JournalEpoch = _journalEpoch,
            AgentEpoch = _spec.AgentEpoch,
            SourceLine = lineNumber,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = readAtUtc,
            EventId = FormatEventId(lineNumber, 1),
            TurnId = turnId,
            IsCompleted = true,
            Origin = origin,
            PromptKey = promptKey,
            Outcome = outcome,
            StopReason = stopReason,
            DurationMs = durationMs,
            QuotaResetAtUtc = quotaReset,
            StructuredOutputJson = structuredOutputJson,
            Errors = ExtractErrors(root),
            Model = !string.IsNullOrWhiteSpace(usageEvent.Model) && !string.Equals(usageEvent.Model, "unknown", StringComparison.Ordinal)
                ? usageEvent.Model
                : null,
            NumTurns = GetOptionalInt32(root, "num_turns"u8),
            DurationApiMs = NormalizeCumulativeDurationApiMs(GetOptionalInt64(root, "duration_api_ms"u8), subtype),
            Diagnostics = BuildTurnDiagnostics(root),
        };
    }

    private static TurnDiagnostics? BuildTurnDiagnostics(JsonElement root)
    {
        string? summary = GetOptionalString(root, "result"u8);
        string? subtype = GetOptionalString(root, "subtype"u8);
        string? terminalReason = GetOptionalString(root, "terminal_reason"u8);
        int? httpStatusCode = GetOptionalInt32(root, "api_error_status"u8);
        string? errorType = GetOptionalString(root, "api_error_type"u8);
        string? errorOrigin = GetOptionalString(root, "api_error_origin"u8);
        string? errorCode = GetOptionalStringOrRawJson(root, "api_error"u8);
        int? safetyStops = GetOptionalInt32(root, "safety_stops"u8);

        if (summary is null
            && subtype is null
            && terminalReason is null
            && httpStatusCode is null
            && errorType is null
            && errorOrigin is null
            && errorCode is null
            && safetyStops is null)
        {
            return null;
        }

        Dictionary<string, string>? metadata = null;
        if (subtype is not null || terminalReason is not null || safetyStops is not null)
        {
            metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            if (subtype is not null)
            {
                metadata["subtype"] = subtype;
            }

            if (terminalReason is not null)
            {
                metadata["terminal_reason"] = terminalReason;
            }

            if (safetyStops is { } stops)
            {
                metadata["safety_stops"] = stops.ToString(CultureInfo.InvariantCulture);
            }
        }

        return new TurnDiagnostics
        {
            HttpStatusCode = httpStatusCode,
            ErrorCode = errorCode,
            ErrorType = errorType,
            ErrorOrigin = errorOrigin,
            Summary = summary,
            ProviderMetadata = metadata,
        };
    }

    private UsageObservedEvent BuildUsageEvent(JsonElement root, ulong lineNumber, DateTimeOffset readAtUtc, string turnId)
    {
        string fallbackModel = _currentModel ?? _spec.Model ?? "unknown";
        decimal? normalizedCumulativeCost = NormalizeCumulativeCostUsd(ClaudeUsageExtractor.GetOptionalDecimal(root, "total_cost_usd"u8));

        ulong inputTokens, outputTokens, cacheReadTokens, cacheWrite5mTokens, cacheWrite1hTokens, contextWindowTokens;
        decimal? estimatedCostUsd;
        string model;

        if (ClaudeUsageExtractor.TryExtractUsageSinceLastResult(root, fallbackModel, out var delta))
        {
            inputTokens = delta.Input;
            outputTokens = delta.Output;
            cacheReadTokens = delta.CacheRead;
            cacheWrite5mTokens = delta.CacheWrite5m;
            cacheWrite1hTokens = delta.CacheWrite1h;
            estimatedCostUsd = delta.CostUsd;
            model = delta.Model;
            contextWindowTokens = delta.ContextWindowTokens;
        }
        else
        {
            (inputTokens, outputTokens, cacheReadTokens, cacheWrite5mTokens, cacheWrite1hTokens) =
                ClaudeUsageExtractor.ExtractUsageTokens(root);
            (model, contextWindowTokens) = ClaudeUsageExtractor.ExtractModelUsage(root, fallbackModel);
            estimatedCostUsd = normalizedCumulativeCost;
        }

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
            TurnId = turnId,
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
        if (reportedTotalCostUsd is not { } reported)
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

    private long? NormalizeCumulativeDurationApiMs(long? reported, string? subtype)
    {
        if (reported is not { } value)
        {
            return null;
        }

        bool isFirstResumeResult = !_hasDurationApiBaseline && _spec.Mode == StartMode.Resume;
        _hasDurationApiBaseline = true;

        long delta = value - _lastCumulativeDurationApiMs;
        if (value > _lastCumulativeDurationApiMs)
        {
            _lastCumulativeDurationApiMs = value;
        }

        if (isFirstResumeResult || string.Equals(subtype, "error_max_budget_usd", StringComparison.Ordinal))
        {
            return null;
        }

        return delta > 0 ? delta : 0;
    }

    private TurnOutcome DetermineTurnOutcome(JsonElement root, bool checkYield)
    {
        if (checkYield && _yieldDetected)
        {
            return TurnOutcome.Yielded;
        }

        string? subtype = GetOptionalString(root, "subtype"u8);
        string? stopReason = GetOptionalString(root, "stop_reason"u8);
        string? terminalReason = GetOptionalString(root, "terminal_reason"u8);
        bool isError = GetOptionalBool(root, "is_error"u8) ?? false;

        if (string.Equals(subtype, "error_max_turns", StringComparison.Ordinal))
        {
            return TurnOutcome.MaxTurns;
        }

        if (string.Equals(subtype, "error_max_budget_usd", StringComparison.Ordinal))
        {
            return TurnOutcome.BudgetExceeded;
        }

        if (string.Equals(stopReason, "interrupted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subtype, "error_interrupted", StringComparison.Ordinal)
            || (terminalReason is not null && terminalReason.StartsWith("aborted_", StringComparison.OrdinalIgnoreCase)))
        {
            return TurnOutcome.Interrupted;
        }

        if (_lastQuotaResetAtUtc is not null && isError)
        {
            return TurnOutcome.QuotaLimit;
        }

        if (string.Equals(stopReason, "refusal", StringComparison.OrdinalIgnoreCase))
        {
            return TurnOutcome.Refusal;
        }

        if (isError || (subtype is not null && subtype.StartsWith("error", StringComparison.Ordinal)))
        {
            return TurnOutcome.Error;
        }

        return TurnOutcome.Success;
    }

    private static List<string> ExtractErrors(JsonElement root)
    {
        if (!root.TryGetProperty("errors"u8, out JsonElement errors) || errors.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<string> list = [];
        foreach (JsonElement item in errors.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? text = item.GetString();
                if (text is not null)
                {
                    list.Add(text);
                }
            }
            else if (item.ValueKind != JsonValueKind.Null)
            {
                list.Add(item.GetRawText());
            }
        }

        return list;
    }

    private static string? GetOptionalStringOrRawJson(JsonElement obj, ReadOnlySpan<byte> propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => prop.GetRawText(),
        };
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
                    writer.WriteString("type"u8, "text"u8);
                    writer.WriteString("text"u8, textBlock.Text);
                    writer.WriteEndObject();
                    break;

                case ImageContentBlock imageBlock:
                    writer.WriteStartObject();
                    writer.WriteString("type"u8, "image"u8);
                    writer.WritePropertyName("source"u8);
                    writer.WriteStartObject();
                    writer.WriteString("type"u8, "base64"u8);
                    writer.WriteString("media_type"u8, imageBlock.MediaType);
                    writer.WriteString("data"u8, imageBlock.Base64Data);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    break;

                case EmbeddedContextBlock embeddedBlock:
                    writer.WriteStartObject();
                    writer.WriteString("type"u8, "text"u8);
                    writer.WriteString("text"u8, embeddedBlock.Text);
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
        if (!toolResultBlock.TryGetProperty("content"u8, out JsonElement content))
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
                if (item.ValueKind == JsonValueKind.Object
                    && string.Equals(GetOptionalString(item, "type"u8), "text", StringComparison.Ordinal))
                {
                    string? text = GetOptionalString(item, "text"u8);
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

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span) =>
        span.IndexOfAnyExcept(s_jsonWhitespace) < 0;

    private static string? GetOptionalString(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool? GetOptionalBool(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private static int? GetOptionalInt32(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out int value)
            ? value
            : null;

    private static long? GetOptionalInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt64(out long value)
            ? value
            : null;

    private static double? GetOptionalDouble(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetDouble(out double value)
            ? value
            : null;

    private static bool HasNonEmptyStringArray(JsonElement obj, ReadOnlySpan<byte> propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset? GetOptionalUnixMsTimestampUtc(JsonElement obj, ReadOnlySpan<byte> propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop)
            || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetInt64(out long unixMs))
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset? GetOptionalTimestampUtc(JsonElement obj, ReadOnlySpan<byte> propertyName)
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

        if (prop.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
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
