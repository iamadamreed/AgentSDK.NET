using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using Microsoft.Extensions.AI;
using AiReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;
using SdkReasoningEffort = AgentSdk.Abstractions.Prompts.ReasoningEffort;

namespace AgentSdk.Extensions.AI;

/// <summary>
/// Adapts an <see cref="IAgentClient"/> to the <see cref="IChatClient"/> abstraction.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Request mapping:</strong> For each call, the session options factory produces a base
/// <see cref="AgentSessionOptions"/> instance. System prompts are concatenated in order with
/// <c>"\n\n"</c>: <see cref="AgentSessionOptions.SystemPromptOverride"/>,
/// <see cref="ChatOptions.Instructions"/>, and any non-blank <see cref="ChatRole.System"/> messages.
/// Non-system messages are prefixed with <c>[role]</c> or <c>[role:author]</c> when multiple non-system
/// messages are supplied or when a single non-system message is not from <see cref="ChatRole.User"/>.
/// </para>
/// <para>
/// <strong>Content &amp; option mapping:</strong>
/// <see cref="TextContent"/>, <see cref="TextReasoningContent"/>, <see cref="FunctionCallContent"/>,
/// and <see cref="FunctionResultContent"/> map to text prompt blocks; image and audio
/// <see cref="DataContent"/> map to <see cref="ImageContentBlock"/> and <see cref="AudioContentBlock"/>;
/// text/JSON <see cref="DataContent"/>, URI-referenced <see cref="DataContent"/>, and
/// <see cref="UriContent"/> map to <see cref="EmbeddedContextBlock"/>; other binary attachments emit a
/// concise summary block. When specified, <see cref="ChatOptions.ConversationId"/>,
/// <see cref="ChatOptions.ModelId"/>, <see cref="ChatOptions.Reasoning"/>, and
/// <see cref="ChatResponseFormatJson.Schema"/> override <see cref="AgentSessionOptions.SessionId"/>,
/// <see cref="AgentSessionOptions.ModelOverride"/>, <see cref="AgentSessionOptions.EffortOverride"/>,
/// and <see cref="AgentSessionOptions.OutputJsonSchema"/>, respectively.
/// </para>
/// <para>
/// <strong>Response &amp; streaming mapping:</strong> Non-streaming calls fall back to
/// <see cref="TurnResult.StructuredOutputJson"/> when <see cref="TurnResult.ResponseText"/> is empty,
/// and expose any non-empty structured output under
/// <c>AdditionalProperties["structured_output_json"]</c> on both <see cref="ChatResponse"/> and the
/// terminal streaming <see cref="ChatResponseUpdate"/>. Streaming calls emit
/// <see cref="ContentDeltaEvent"/> chunks and suppress duplicate completed <c>assistant_text</c>
/// <see cref="TranscriptItemEvent"/> items matching an already-streamed <c>ItemId</c>.
/// Tool call/result transcript items are emitted with <see cref="FunctionCallContent.InformationalOnly"/>
/// set to <see langword="true"/> on calls. <see cref="TurnOutcome.Success"/> maps to
/// <see cref="ChatFinishReason.Stop"/>; <see cref="TurnOutcome.MaxTurns"/>,
/// <see cref="TurnOutcome.BudgetExceeded"/>, and <see cref="TurnOutcome.QuotaLimit"/> map to
/// <see cref="ChatFinishReason.Length"/>; <see cref="TurnOutcome.Yielded"/> maps to
/// <see cref="ChatFinishReason.ToolCalls"/>; <see cref="TurnOutcome.Refusal"/> maps to
/// <see cref="ChatFinishReason.ContentFilter"/>; other outcomes yield <see langword="null"/>.
/// Token counts in <see cref="UsageDetails"/> are clamped/saturated to <see cref="long"/>.
/// </para>
/// <para>
/// <strong>Service lookup &amp; lifetime:</strong> <see cref="GetService"/> returns
/// <see cref="ChatClientMetadata"/>, this adapter, or the underlying <see cref="IAgentClient"/> when
/// <c>serviceKey</c> is <see langword="null"/>. <see cref="Dispose"/> is a no-op because the caller owns
/// the underlying <see cref="IAgentClient"/>.
/// </para>
/// </remarks>
public sealed class AgentClientChatClient : IChatClient
{
    private const string DefaultProviderName = "AgentSdk";
    private const string StructuredOutputKey = "structured_output_json";

    private readonly IAgentClient _agentClient;
    private readonly Func<AgentSessionOptions> _sessionOptionsFactory;
    private readonly bool _closeAfterRun;
    private readonly ChatClientMetadata _metadata;

    /// <summary>
    /// Initializes a new instance of <see cref="AgentClientChatClient"/> using a session options factory
    /// with default metadata and <c>closeAfterRun = true</c>.
    /// </summary>
    /// <param name="agentClient">The underlying agent client.</param>
    /// <param name="sessionOptionsFactory">Factory creating base <see cref="AgentSessionOptions"/> for each request.</param>
    public AgentClientChatClient(
        IAgentClient agentClient,
        Func<AgentSessionOptions> sessionOptionsFactory)
        : this(agentClient, sessionOptionsFactory, providerName: null, defaultModelId: null, closeAfterRun: true)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="AgentClientChatClient"/> using a session options factory.
    /// </summary>
    /// <param name="agentClient">The underlying agent client.</param>
    /// <param name="sessionOptionsFactory">Factory creating base <see cref="AgentSessionOptions"/> for each request.</param>
    /// <param name="providerName">Optional provider name reported in <see cref="ChatClientMetadata"/>.</param>
    /// <param name="defaultModelId">Optional default model identifier reported in <see cref="ChatClientMetadata"/>.</param>
    /// <param name="closeAfterRun">Whether to close each run session upon completion.</param>
    public AgentClientChatClient(
        IAgentClient agentClient,
        Func<AgentSessionOptions> sessionOptionsFactory,
        string? providerName,
        string? defaultModelId,
        bool closeAfterRun)
    {
        ArgumentNullException.ThrowIfNull(agentClient);
        ArgumentNullException.ThrowIfNull(sessionOptionsFactory);

        _agentClient = agentClient;
        _sessionOptionsFactory = sessionOptionsFactory;
        _closeAfterRun = closeAfterRun;
        _metadata = new ChatClientMetadata(
            string.IsNullOrWhiteSpace(providerName) ? DefaultProviderName : providerName,
            defaultModelId: defaultModelId);
    }

    /// <summary>
    /// Initializes a new instance of <see cref="AgentClientChatClient"/> with base session settings.
    /// </summary>
    /// <param name="agentClient">The underlying agent client.</param>
    /// <param name="workingDirectory">Working directory assigned to created sessions.</param>
    /// <param name="agent">Optional agent slug or profile name.</param>
    /// <param name="provider">Optional provider identifier override.</param>
    /// <param name="defaultModelId">Optional default model identifier reported in <see cref="ChatClientMetadata"/>.</param>
    /// <param name="closeAfterRun">Whether to close each run session upon completion.</param>
    public AgentClientChatClient(
        IAgentClient agentClient,
        string workingDirectory,
        string? agent = null,
        AgentProviderId? provider = null,
        string? defaultModelId = null,
        bool closeAfterRun = true)
        : this(
            agentClient,
            () => new AgentSessionOptions
            {
                WorkingDirectory = workingDirectory,
                Agent = agent,
                ProviderOverride = provider,
            },
            provider?.Value,
            defaultModelId,
            closeAfterRun)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        AgentRunRequest request = BuildRunRequest(messages, options);
        AgentRunResult result = await _agentClient.RunAsync(request, cancellationToken).ConfigureAwait(false);

        string responseText = string.IsNullOrEmpty(result.Turn.ResponseText) && !string.IsNullOrEmpty(result.Turn.StructuredOutputJson)
            ? result.Turn.StructuredOutputJson
            : result.Turn.ResponseText;

        ChatMessage assistantMessage = new(ChatRole.Assistant, responseText)
        {
            MessageId = result.Turn.TurnId,
        };

        ChatResponse response = new(assistantMessage)
        {
            ResponseId = result.Turn.TurnId,
            ConversationId = result.Turn.SessionId.Value,
            ModelId = options?.ModelId ?? _metadata.DefaultModelId,
            CreatedAt = result.FinalSnapshot.UpdatedAtUtc,
            FinishReason = MapFinishReason(result.Turn.Outcome),
            Usage = MapUsage(result.Turn.Usage.InputTokens, result.Turn.Usage.OutputTokens, result.Turn.Usage.CacheReadTokens),
        };

        if (!string.IsNullOrEmpty(result.Turn.StructuredOutputJson))
        {
            response.AdditionalProperties ??= [];
            response.AdditionalProperties[StructuredOutputKey] = result.Turn.StructuredOutputJson;
        }

        return response;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        AgentRunRequest request = BuildRunRequest(messages, options);
        string? modelId = options?.ModelId ?? _metadata.DefaultModelId;
        StreamedItemTracker streamedItemIds = default;

        await foreach (AgentEvent agentEvent in _agentClient
            .StreamRunAsync(request, cancellationToken)
            .ConfigureAwait(false))
        {
            ChatResponseUpdate? update = MapEvent(agentEvent, modelId, ref streamedItemIds);
            if (update is not null)
            {
                yield return update;
            }
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(ChatClientMetadata))
        {
            return _metadata;
        }

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        if (serviceType.IsInstanceOfType(_agentClient))
        {
            return _agentClient;
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // The underlying IAgentClient is owned by the caller.
    }

    private AgentRunRequest BuildRunRequest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        AgentSessionOptions baseSession = _sessionOptionsFactory()
            ?? throw new InvalidOperationException("The session options factory returned null.");

        string? combinedSystemPrompt = null;
        StringBuilder? systemBuilder = null;
        AppendSystemPart(ref combinedSystemPrompt, ref systemBuilder, baseSession.SystemPromptOverride);
        AppendSystemPart(ref combinedSystemPrompt, ref systemBuilder, options?.Instructions);

        List<ChatMessage> nonSystemMessages = PartitionMessages(messages, ref combinedSystemPrompt, ref systemBuilder);
        if (systemBuilder is not null)
        {
            combinedSystemPrompt = systemBuilder.ToString();
        }

        PromptInput prompt = BuildPromptInput(nonSystemMessages);
        AgentSessionOptions session = ApplyChatOptions(baseSession, options, combinedSystemPrompt);

        return new AgentRunRequest
        {
            Session = session,
            Prompt = prompt,
            CloseAfterRun = _closeAfterRun,
        };
    }

    private static List<ChatMessage> PartitionMessages(
        IEnumerable<ChatMessage> messages,
        ref string? firstSystemPart,
        ref StringBuilder? systemBuilder)
    {
        int capacity = messages.TryGetNonEnumeratedCount(out int count) ? count : 0;
        List<ChatMessage> nonSystemMessages = capacity > 0 ? new(capacity) : [];
        foreach (ChatMessage? message in messages)
        {
            if (message is null)
            {
                continue;
            }

            if (message.Role == ChatRole.System)
            {
                AppendSystemPart(ref firstSystemPart, ref systemBuilder, message.Text);
                continue;
            }

            nonSystemMessages.Add(message);
        }

        return nonSystemMessages;
    }

    private static PromptInput BuildPromptInput(List<ChatMessage> nonSystemMessages)
    {
        bool includeRolePrefix = nonSystemMessages.Count > 1
            || (nonSystemMessages.Count == 1 && nonSystemMessages[0].Role != ChatRole.User);

        List<PromptContentBlock> blocks = nonSystemMessages.Count > 0 ? new(nonSystemMessages.Count) : [];
        foreach (ChatMessage message in nonSystemMessages)
        {
            AppendMessageBlocks(message, includeRolePrefix, blocks);
        }

        if (blocks.Count == 0)
        {
            blocks.Add(new TextContentBlock(string.Empty));
        }

        return new PromptInput(blocks);
    }

    private static AgentSessionOptions ApplyChatOptions(
        AgentSessionOptions baseSession,
        ChatOptions? options,
        string? combinedSystemPrompt)
    {
        string? outputJsonSchema = baseSession.OutputJsonSchema;
        if (options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema })
        {
            outputJsonSchema = schema.GetRawText();
        }

        SdkReasoningEffort? effortOverride = MapReasoningEffort(options?.Reasoning?.Effort)
            ?? baseSession.EffortOverride;

        SessionId? sessionId = !string.IsNullOrWhiteSpace(options?.ConversationId)
            ? new SessionId(options.ConversationId)
            : baseSession.SessionId;

        string? modelOverride = !string.IsNullOrWhiteSpace(options?.ModelId)
            ? options.ModelId
            : baseSession.ModelOverride;

        return baseSession with
        {
            SessionId = sessionId,
            ModelOverride = modelOverride,
            SystemPromptOverride = combinedSystemPrompt,
            EffortOverride = effortOverride,
            OutputJsonSchema = outputJsonSchema,
        };
    }

    private static void AppendSystemPart(ref string? first, ref StringBuilder? builder, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (builder is not null)
        {
            builder.Append("\n\n").Append(value);
        }
        else if (first is null)
        {
            first = value;
        }
        else
        {
            builder = new StringBuilder(first.Length + 2 + value.Length);
            builder.Append(first).Append("\n\n").Append(value);
        }
    }

    private static void AppendMessageBlocks(
        ChatMessage message,
        bool includeRolePrefix,
        List<PromptContentBlock> blocks)
    {
        string rolePrefix = includeRolePrefix ? FormatRolePrefix(message) : string.Empty;
        bool prefixApplied = false;

        foreach (AIContent content in message.Contents)
        {
            switch (content)
            {
                case TextContent textContent when !string.IsNullOrEmpty(textContent.Text):
                    blocks.Add(new TextContentBlock(prefixApplied ? textContent.Text : rolePrefix + textContent.Text));
                    prefixApplied = true;
                    break;

                case TextReasoningContent reasoningContent when !string.IsNullOrEmpty(reasoningContent.Text):
                    string reasoningText = $"{(prefixApplied ? string.Empty : rolePrefix)}[Reasoning] {reasoningContent.Text}";
                    blocks.Add(new TextContentBlock(reasoningText));
                    prefixApplied = true;
                    break;

                case DataContent dataContent:
                    blocks.Add(MapDataContent(dataContent));
                    break;

                case UriContent uriContent:
                    string uriText = uriContent.Uri.ToString();
                    blocks.Add(new EmbeddedContextBlock(uriText, uriContent.MediaType, uriText));
                    break;

                case FunctionCallContent functionCall:
                    string callText = $"{(prefixApplied ? string.Empty : rolePrefix)}[ToolCall {functionCall.CallId}: {functionCall.Name}]";
                    blocks.Add(new TextContentBlock(callText));
                    prefixApplied = true;
                    break;

                case FunctionResultContent functionResult:
                    string resultValue = Convert.ToString(functionResult.Result, CultureInfo.InvariantCulture) ?? string.Empty;
                    string resultText = $"{(prefixApplied ? string.Empty : rolePrefix)}[ToolResult {functionResult.CallId}: {resultValue}]";
                    blocks.Add(new TextContentBlock(resultText));
                    prefixApplied = true;
                    break;
            }
        }
    }

    private static PromptContentBlock MapDataContent(DataContent dataContent)
    {
        if (!dataContent.Base64Data.IsEmpty)
        {
            if (dataContent.HasTopLevelMediaType("image"))
            {
                return new ImageContentBlock(dataContent.MediaType, dataContent.Base64Data.ToString());
            }

            if (dataContent.HasTopLevelMediaType("audio"))
            {
                return new AudioContentBlock(dataContent.MediaType, dataContent.Base64Data.ToString());
            }

            if (dataContent.HasTopLevelMediaType("text")
                || string.Equals(dataContent.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                string decoded = Encoding.UTF8.GetString(dataContent.Data.Span);
                return new EmbeddedContextBlock(dataContent.Name ?? "data:", dataContent.MediaType, decoded);
            }

            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"[Attachment: {dataContent.MediaType}, {dataContent.Data.Length} bytes]");
            return new TextContentBlock(summary);
        }

        string referenceUri = dataContent.Uri;
        return new EmbeddedContextBlock(referenceUri, dataContent.MediaType, referenceUri);
    }

    private static string FormatRolePrefix(ChatMessage message)
    {
        return string.IsNullOrWhiteSpace(message.AuthorName)
            ? $"[{message.Role.Value}] "
            : $"[{message.Role.Value}:{message.AuthorName}] ";
    }

    private static ChatResponseUpdate? MapEvent(
        AgentEvent agentEvent,
        string? modelId,
        ref StreamedItemTracker streamedItemIds)
    {
        switch (agentEvent)
        {
            case ContentDeltaEvent delta:
                return MapContentDelta(delta, modelId, ref streamedItemIds);

            case TranscriptItemEvent item when item.IsCompleted:
                return MapTranscriptItem(item, modelId, in streamedItemIds);

            case UsageObservedEvent usage:
                return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(MapUsage(usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens))])
                {
                    ConversationId = usage.SessionId.Value,
                    ResponseId = usage.TurnId,
                    ModelId = string.IsNullOrEmpty(usage.Model) ? modelId : usage.Model,
                    CreatedAt = usage.SourceTimestampUtc,
                };

            case TurnEvent turn when turn.IsCompleted:
                ChatResponseUpdate completion = new()
                {
                    Role = ChatRole.Assistant,
                    ConversationId = turn.SessionId.Value,
                    ResponseId = turn.TurnId,
                    FinishReason = MapFinishReason(turn.Outcome),
                    ModelId = modelId,
                    CreatedAt = turn.SourceTimestampUtc,
                };

                if (!string.IsNullOrEmpty(turn.StructuredOutputJson))
                {
                    completion.AdditionalProperties ??= [];
                    completion.AdditionalProperties[StructuredOutputKey] = turn.StructuredOutputJson;
                }

                return completion;

            default:
                return null;
        }
    }

    private static ChatResponseUpdate? MapContentDelta(
        ContentDeltaEvent delta,
        string? modelId,
        ref StreamedItemTracker streamedItemIds)
    {
        if (delta.ParentToolUseId is not null)
        {
            return null;
        }

        if (delta.Kind == ContentDeltaKind.Text)
        {
            streamedItemIds.Record(delta.ItemId);
            return new ChatResponseUpdate(ChatRole.Assistant, delta.DeltaText)
            {
                ConversationId = delta.SessionId.Value,
                MessageId = delta.ItemId,
                ModelId = modelId,
                CreatedAt = delta.SourceTimestampUtc,
            };
        }

        if (delta.Kind == ContentDeltaKind.Thinking)
        {
            return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(delta.DeltaText)])
            {
                ConversationId = delta.SessionId.Value,
                MessageId = delta.ItemId,
                ModelId = modelId,
                CreatedAt = delta.SourceTimestampUtc,
            };
        }

        return null;
    }

    private static ChatResponseUpdate? MapTranscriptItem(
        TranscriptItemEvent item,
        string? modelId,
        in StreamedItemTracker streamedItemIds)
    {
        AIContent? content = item.Kind switch
        {
            "assistant_text" when item.ParentToolUseId is null && !streamedItemIds.Contains(item.ItemId) && !string.IsNullOrEmpty(item.Text)
                => new TextContent(item.Text),
            "thinking" when !string.IsNullOrEmpty(item.Text)
                => new TextReasoningContent(item.Text),
            "tool_call" when !string.IsNullOrEmpty(item.ToolCallId) && !string.IsNullOrEmpty(item.ToolName)
                => new FunctionCallContent(item.ToolCallId, item.ToolName, ParseToolArguments(item.ToolInputJson))
                {
                    InformationalOnly = true,
                },
            "tool_result" when !string.IsNullOrEmpty(item.ToolCallId)
                => new FunctionResultContent(item.ToolCallId, item.Text)
                {
                    Exception = item.IsError
                        ? new InvalidOperationException(item.Text ?? "Tool execution failed.")
                        : null,
                },
            _ => null,
        };

        if (content is null)
        {
            return null;
        }

        return new ChatResponseUpdate(ChatRole.Assistant, [content])
        {
            ConversationId = item.SessionId.Value,
            MessageId = item.ItemId,
            ModelId = modelId,
            CreatedAt = item.SourceTimestampUtc,
        };
    }

    private static Dictionary<string, object?>? ParseToolArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, object?> arguments = new(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                arguments[property.Name] = property.Value.Clone();
            }

            return arguments;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SdkReasoningEffort? MapReasoningEffort(AiReasoningEffort? effort)
    {
        return effort switch
        {
            AiReasoningEffort.Low => SdkReasoningEffort.Low,
            AiReasoningEffort.Medium => SdkReasoningEffort.Medium,
            AiReasoningEffort.High => SdkReasoningEffort.High,
            AiReasoningEffort.ExtraHigh => SdkReasoningEffort.ExtraHigh,
            _ => null,
        };
    }

    private static ChatFinishReason? MapFinishReason(TurnOutcome outcome)
    {
        return outcome switch
        {
            TurnOutcome.Success => ChatFinishReason.Stop,
            TurnOutcome.MaxTurns or TurnOutcome.BudgetExceeded or TurnOutcome.QuotaLimit => ChatFinishReason.Length,
            TurnOutcome.Yielded => ChatFinishReason.ToolCalls,
            TurnOutcome.Refusal => ChatFinishReason.ContentFilter,
            _ => null,
        };
    }

    private static UsageDetails MapUsage(ulong inputTokens, ulong outputTokens, ulong cacheReadTokens)
    {
        long input = ClampToInt64(inputTokens);
        long output = ClampToInt64(outputTokens);
        long cached = ClampToInt64(cacheReadTokens);

        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            TotalTokenCount = SaturatingAdd(input, output),
            CachedInputTokenCount = cached > 0 ? cached : null,
        };
    }

    private struct StreamedItemTracker
    {
        private string? _firstItemId;
        private string? _lastItemId;
        private HashSet<string>? _extraItemIds;

        public void Record(string itemId)
        {
            if (_firstItemId is null)
            {
                _firstItemId = itemId;
                _lastItemId = itemId;
                return;
            }

            if (string.Equals(_lastItemId, itemId, StringComparison.Ordinal)
                || string.Equals(_firstItemId, itemId, StringComparison.Ordinal))
            {
                _lastItemId = itemId;
                return;
            }

            _extraItemIds ??= new HashSet<string>(StringComparer.Ordinal);
            _extraItemIds.Add(itemId);
            _lastItemId = itemId;
        }

        public readonly bool Contains(string itemId)
        {
            if (_firstItemId is null)
            {
                return false;
            }

            if (string.Equals(_firstItemId, itemId, StringComparison.Ordinal)
                || string.Equals(_lastItemId, itemId, StringComparison.Ordinal))
            {
                return true;
            }

            return _extraItemIds is not null && _extraItemIds.Contains(itemId);
        }
    }

    private static long ClampToInt64(ulong value)
    {
        return value > long.MaxValue ? long.MaxValue : (long)value;
    }

    private static long SaturatingAdd(long left, long right)
    {
        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }
}
