using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.AI;
using AgentSdk.Testing;
using Microsoft.Extensions.AI;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using AiReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;
using SdkReasoningEffort = AgentSdk.Abstractions.Prompts.ReasoningEffort;

namespace AgentSdk.Extensions.Tests;

public sealed class AgentClientChatClientTests
{
    private static readonly DateTimeOffset BaseTime = SessionTestFixtures.DefaultTimestampUtc;
    private static readonly SessionId DefaultSessionId = new("sess-ai-1");

    [Test]
    public async Task Constructors_And_AsIChatClient_Overloads_Validate_Arguments_And_Expose_Metadata()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            await Assert.That(() => new AgentClientChatClient(null!, () => SessionTestFixtures.CreateSessionOptions()))
                .Throws<ArgumentNullException>();
            await Assert.That(() => new AgentClientChatClient(fake, null!))
                .Throws<ArgumentNullException>();
            await Assert.That(() => new AgentClientChatClient(fake, "   "))
                .Throws<ArgumentException>();

            using IChatClient fromFactory = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());
            await Assert.That(fromFactory.GetService<ChatClientMetadata>()?.ProviderName).IsEqualTo("AgentSdk");

            using IChatClient fromCustomFactory = fake.AsIChatClient(
                () => SessionTestFixtures.CreateSessionOptions(),
                providerName: "CustomProvider",
                defaultModelId: "model-x",
                closeAfterRun: false);
            ChatClientMetadata? customMeta = fromCustomFactory.GetService<ChatClientMetadata>();
            await Assert.That(customMeta?.ProviderName).IsEqualTo("CustomProvider");
            await Assert.That(customMeta?.DefaultModelId).IsEqualTo("model-x");

            using IChatClient fromSettings = fake.AsIChatClient(
                workingDirectory: "/tmp/work",
                agent: "dotnet-expert",
                provider: AgentProviderId.Grok,
                defaultModelId: "grok-4",
                closeAfterRun: true);
            ChatClientMetadata? settingsMeta = fromSettings.GetService<ChatClientMetadata>();
            await Assert.That(settingsMeta?.ProviderName).IsEqualTo("grok");
            await Assert.That(settingsMeta?.DefaultModelId).IsEqualTo("grok-4");
        }
    }

    [Test]
    public async Task GetResponseAsync_Null_Messages_And_Null_Factory_Result_Throw()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            using IChatClient chat = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());
            await Assert.That(async () => await chat.GetResponseAsync(null!).ConfigureAwait(false))
                .Throws<ArgumentNullException>();

            using IChatClient nullFactoryChat = fake.AsIChatClient(() => null!);
            await Assert.That(async () => await nullFactoryChat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ConfigureAwait(false))
                .Throws<InvalidOperationException>();
        }
    }

    [Test]
    public async Task GetResponseAsync_Single_User_Message_Omits_Role_Prefix_And_Maps_Metadata()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            fake.EnqueueRunResult(SessionTestFixtures.CreateRunResult(
                sessionId: DefaultSessionId,
                responseText: "hello back",
                outcome: TurnOutcome.Success,
                usage: new TurnUsage { InputTokens = 100, OutputTokens = 25, CacheReadTokens = 40 },
                updatedAtUtc: BaseTime));

            using IChatClient chat = fake.AsIChatClient(
                () => SessionTestFixtures.CreateSessionOptions(),
                providerName: "claude",
                defaultModelId: "default-model",
                closeAfterRun: false);

            ChatResponse response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ConfigureAwait(false);

            AgentRunRequest captured = fake.RunRequests[0];
            await Assert.That(captured.CloseAfterRun).IsFalse();
            await Assert.That(((TextContentBlock)captured.Prompt.Blocks[0]).Text).IsEqualTo("hello");
            await Assert.That(response.Text).IsEqualTo("hello back");
            await Assert.That(response.ConversationId).IsEqualTo(DefaultSessionId.Value);
            await Assert.That(response.ModelId).IsEqualTo("default-model");
            await Assert.That(response.CreatedAt).IsEqualTo(BaseTime);
            await Assert.That(response.FinishReason).IsEqualTo(ChatFinishReason.Stop);
            await Assert.That(response.Usage?.InputTokenCount).IsEqualTo(100L);
            await Assert.That(response.Usage?.OutputTokenCount).IsEqualTo(25L);
            await Assert.That(response.Usage?.TotalTokenCount).IsEqualTo(125L);
            await Assert.That(response.Usage?.CachedInputTokenCount).IsEqualTo(40L);
        }
    }

    [Test]
    public async Task GetResponseAsync_Maps_MultiTurn_System_Instructions_All_Content_Types_And_Options()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            fake.EnqueueRunResult(SessionTestFixtures.CreateRunResult(
                sessionId: DefaultSessionId,
                responseText: string.Empty,
                structuredOutputJson: """{"ok":true}""",
                outcome: TurnOutcome.Yielded,
                usage: new TurnUsage { InputTokens = (ulong)long.MaxValue + 5, OutputTokens = 10, CacheReadTokens = 0 }));

            using IChatClient chat = fake.AsIChatClient(() => new AgentSessionOptions
            {
                WorkingDirectory = "/tmp/repo",
                SystemPromptOverride = "base-system",
            });

            using JsonDocument schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}}}""");
            ChatOptions options = new()
            {
                Instructions = "opt-instructions",
                ConversationId = "sess-override",
                ModelId = "model-override",
                ResponseFormat = ChatResponseFormat.ForJsonSchema(schemaDoc.RootElement),
                Reasoning = new ReasoningOptions { Effort = AiReasoningEffort.ExtraHigh },
            };

            ChatResponse response = await chat.GetResponseAsync(BuildMultiTurnMessages(), options).ConfigureAwait(false);
            await AssertMultiTurnRequestAndResponseAsync(fake.RunRequests[0], response).ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments(TurnOutcome.Success, "stop")]
    [Arguments(TurnOutcome.MaxTurns, "length")]
    [Arguments(TurnOutcome.BudgetExceeded, "length")]
    [Arguments(TurnOutcome.QuotaLimit, "length")]
    [Arguments(TurnOutcome.Yielded, "tool_calls")]
    [Arguments(TurnOutcome.Refusal, "content_filter")]
    [Arguments(TurnOutcome.Error, null)]
    [Arguments(TurnOutcome.Interrupted, null)]
    public async Task GetResponseAsync_Maps_All_TurnOutcomes_To_FinishReasons(TurnOutcome outcome, string? expectedReason)
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            fake.EnqueueRunResult(SessionTestFixtures.CreateRunResult(sessionId: DefaultSessionId, outcome: outcome));
            using IChatClient chat = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());

            ChatResponse response = await chat.GetResponseAsync([new ChatMessage(ChatRole.System, "only-system")]).ConfigureAwait(false);
            await Assert.That(fake.RunRequests[0].Prompt.Blocks.Count).IsEqualTo(1);
            await Assert.That(((TextContentBlock)fake.RunRequests[0].Prompt.Blocks[0]).Text).IsEqualTo(string.Empty);
            await Assert.That(response.FinishReason?.Value).IsEqualTo(expectedReason);
        }
    }

    [Test]
    [Arguments(AiReasoningEffort.Low, SdkReasoningEffort.Low)]
    [Arguments(AiReasoningEffort.Medium, SdkReasoningEffort.Medium)]
    [Arguments(AiReasoningEffort.High, SdkReasoningEffort.High)]
    [Arguments(AiReasoningEffort.ExtraHigh, SdkReasoningEffort.ExtraHigh)]
    public async Task GetResponseAsync_Maps_All_Reasoning_Effort_Levels(AiReasoningEffort aiEffort, SdkReasoningEffort sdkEffort)
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            fake.EnqueueRunResult(SessionTestFixtures.CreateRunResult(sessionId: DefaultSessionId));
            using IChatClient chat = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());

            await chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "think")],
                new ChatOptions { Reasoning = new ReasoningOptions { Effort = aiEffort } }).ConfigureAwait(false);

            await Assert.That(fake.RunRequests[0].Session.EffortOverride).IsEqualTo(sdkEffort);
        }
    }

    [Test]
    public async Task GetStreamingResponseAsync_Deduplicates_Streamed_Text_And_Maps_All_Events()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            fake.EnqueueStreamEvents(BuildStreamingEventScript());
            using IChatClient chat = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());

            List<ChatResponseUpdate> updates = [];
            await foreach (ChatResponseUpdate update in chat
                .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")], new ChatOptions { ModelId = "fallback-model" })
                .ConfigureAwait(false))
            {
                updates.Add(update);
            }

            await AssertStreamingUpdatesAsync(updates).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task GetStreamingResponseAsync_Filters_Delta_Kinds_Subagents_And_Maps_Refusal()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            fake.EnqueueStreamEvents(
            [
                SessionTestFixtures.CreateContentDelta(DefaultSessionId, "root-text", "hello ", eventId: "d1") with
                {
                    Kind = ContentDeltaKind.Text,
                },
                SessionTestFixtures.CreateContentDelta(DefaultSessionId, "root-think", "pondering", eventId: "d2") with
                {
                    Kind = ContentDeltaKind.Thinking,
                },
                SessionTestFixtures.CreateContentDelta(DefaultSessionId, "root-tool-json", """{"a":""", eventId: "d3") with
                {
                    Kind = ContentDeltaKind.ToolInputJson,
                },
                SessionTestFixtures.CreateContentDelta(DefaultSessionId, "sub-text", "hidden-sub", eventId: "d4") with
                {
                    Kind = ContentDeltaKind.Text,
                    ParentToolUseId = "toolu_parent_1",
                },
                SessionTestFixtures.CreateContentDelta(DefaultSessionId, "sub-think", "hidden-think", eventId: "d5") with
                {
                    Kind = ContentDeltaKind.Thinking,
                    ParentToolUseId = "toolu_parent_1",
                },
                MakeTranscriptItem(1, "root-text", "assistant_text", true, text: "hello ", eventId: "t1"),
                MakeTranscriptItem(2, "sub-tx", "assistant_text", true, text: "sub-final", eventId: "t2") with
                {
                    ParentToolUseId = "toolu_parent_1",
                },
                SessionTestFixtures.CreateTurnCompleted(DefaultSessionId, outcome: TurnOutcome.Refusal, sequence: 3, eventId: "t3"),
            ]);

            using IChatClient chat = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());
            List<ChatResponseUpdate> updates = [];
            await foreach (ChatResponseUpdate update in chat
                .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])
                .ConfigureAwait(false))
            {
                updates.Add(update);
            }

            await Assert.That(updates.Count).IsEqualTo(3);
            await Assert.That(updates[0].Text).IsEqualTo("hello ");
            await Assert.That(updates[1].Contents[0]).IsTypeOf<TextReasoningContent>();
            await Assert.That(((TextReasoningContent)updates[1].Contents[0]).Text).IsEqualTo("pondering");
            await Assert.That(updates[2].FinishReason).IsEqualTo(ChatFinishReason.ContentFilter);
        }
    }

    [Test]
    public async Task GetService_And_Dispose_Follow_Contract_And_Do_Not_Dispose_Caller_Client()
    {
        FakeAgentClient fake = new();
        await using (fake.ConfigureAwait(false))
        {
            using IChatClient chat = fake.AsIChatClient(() => SessionTestFixtures.CreateSessionOptions());

            await Assert.That(() => chat.GetService(null!)).Throws<ArgumentNullException>();
            await Assert.That(chat.GetService(typeof(ChatClientMetadata), serviceKey: "k")).IsNull();
            await Assert.That(chat.GetService(typeof(ChatClientMetadata))).IsNotNull();
            await Assert.That(chat.GetService(typeof(IChatClient))).IsSameReferenceAs(chat);
            await Assert.That(chat.GetService(typeof(IAgentClient))).IsSameReferenceAs(fake);
            await Assert.That(chat.GetService(typeof(string))).IsNull();

            chat.Dispose();
            await Assert.That(fake.IsDisposed).IsFalse();
        }
    }

    private static List<ChatMessage> BuildMultiTurnMessages() =>
    [
        new(ChatRole.System, "msg-system"),
        new(ChatRole.System, "   "),
        null!,
        new(ChatRole.User, [
            new TextContent("look"),
            new TextReasoningContent("thinking"),
            new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
            new DataContent(new byte[] { 4, 5, 6 }, "audio/wav"),
            new DataContent(Encoding.UTF8.GetBytes("{\"a\":1}"), "application/json") { Name = "payload.json" },
            new DataContent(Encoding.UTF8.GetBytes("hello"), "text/plain") { Name = "note.txt" },
            new DataContent(new byte[] { 9, 8, 7, 6 }, "application/octet-stream"),
            new DataContent("data:application/pdf;base64,", "application/pdf"),
            new UriContent(new Uri("https://example.com/page"), "text/html"),
        ])
        {
            AuthorName = "alice",
        },
        new(ChatRole.Assistant, [new FunctionCallContent("call-1", "read_file")]),
        new(ChatRole.Tool, [new FunctionResultContent("call-1", "contents")]),
    ];

    private static async Task AssertMultiTurnRequestAndResponseAsync(AgentRunRequest req, ChatResponse response)
    {
        await Assert.That(req.Session.SystemPromptOverride).IsEqualTo("base-system\n\nopt-instructions\n\nmsg-system");
        await Assert.That(req.Session.SessionId?.Value).IsEqualTo("sess-override");
        await Assert.That(req.Session.ModelOverride).IsEqualTo("model-override");
        await Assert.That(req.Session.EffortOverride).IsEqualTo(SdkReasoningEffort.ExtraHigh);
        await Assert.That(req.Session.OutputJsonSchema).IsNotNull();

        await Assert.That(req.Prompt.Blocks.Count).IsEqualTo(11);
        await Assert.That(((TextContentBlock)req.Prompt.Blocks[0]).Text).IsEqualTo("[user:alice] look");
        await Assert.That(((TextContentBlock)req.Prompt.Blocks[1]).Text).IsEqualTo("[Reasoning] thinking");
        await Assert.That(req.Prompt.Blocks[2]).IsTypeOf<ImageContentBlock>();
        await Assert.That(req.Prompt.Blocks[3]).IsTypeOf<AudioContentBlock>();
        await Assert.That(((EmbeddedContextBlock)req.Prompt.Blocks[4]).Uri).IsEqualTo("payload.json");
        await Assert.That(((EmbeddedContextBlock)req.Prompt.Blocks[5]).Uri).IsEqualTo("note.txt");
        await Assert.That(((TextContentBlock)req.Prompt.Blocks[6]).Text).Contains("4 bytes");
        await Assert.That(((EmbeddedContextBlock)req.Prompt.Blocks[7]).Uri).IsEqualTo("data:application/pdf;base64,");
        await Assert.That(((EmbeddedContextBlock)req.Prompt.Blocks[8]).Uri).IsEqualTo("https://example.com/page");
        await Assert.That(((TextContentBlock)req.Prompt.Blocks[9]).Text).IsEqualTo("[assistant] [ToolCall call-1: read_file]");
        await Assert.That(((TextContentBlock)req.Prompt.Blocks[10]).Text).IsEqualTo("[tool] [ToolResult call-1: contents]");

        await Assert.That(response.Text).IsEqualTo("""{"ok":true}""");
        await Assert.That(response.FinishReason).IsEqualTo(ChatFinishReason.ToolCalls);
        await Assert.That(response.AdditionalProperties?["structured_output_json"]).IsEqualTo("""{"ok":true}""");
        await Assert.That(response.Usage?.InputTokenCount).IsEqualTo(long.MaxValue);
        await Assert.That(response.Usage?.TotalTokenCount).IsEqualTo(long.MaxValue);
        await Assert.That(response.Usage?.CachedInputTokenCount).IsNull();
    }

    private static AgentEvent[] BuildStreamingEventScript() =>
    [
        SessionTestFixtures.CreateContentDelta(DefaultSessionId, "item-streamed", "chunk-1", eventId: "e1"),
        MakeTranscriptItem(1, "item-streamed", "assistant_text", true, text: "chunk-1", eventId: "e2"),
        MakeTranscriptItem(2, "item-unstreamed", "assistant_text", true, text: "full-text", eventId: "e3"),
        MakeTranscriptItem(3, "item-think", "thinking", true, text: "deep thought", eventId: "e4"),
        MakeTranscriptItem(4, "item-call-ok", "tool_call", true, toolCallId: "tc-1", toolName: "read_file", toolInputJson: """{"path":"README.md"}""", eventId: "e5"),
        MakeTranscriptItem(5, "item-call-bad-json", "tool_call", true, toolCallId: "tc-2", toolName: "write_file", toolInputJson: "{not-json", eventId: "e6"),
        MakeTranscriptItem(6, "item-call-array", "tool_call", true, toolCallId: "tc-3", toolName: "list_dir", toolInputJson: "[1,2,3]", eventId: "e7"),
        MakeTranscriptItem(7, "item-res-ok", "tool_result", true, toolCallId: "tc-1", text: "ok", isError: false, eventId: "e8"),
        MakeTranscriptItem(8, "item-res-err", "tool_result", true, toolCallId: "tc-2", text: "boom", isError: true, eventId: "e9"),
        MakeTranscriptItem(9, "item-incomplete", "assistant_text", false, text: "ignored", eventId: "e10"),
        MakeUsageEvent(10, "reported-model", 10, 20, 5, "e11"),
        MakeUsageEvent(11, string.Empty, 1, 2, 0, "e12"),
        new NoticeEvent
        {
            SessionId = DefaultSessionId,
            Sequence = 12,
            JournalEpoch = "j1",
            Level = "info",
            Code = "test.notice",
            Message = "ignored notice",
            SourceTimestampUtc = BaseTime,
            PublishedAtUtc = BaseTime,
            EventId = "e13",
        },
        SessionTestFixtures.CreateTurnCompleted(DefaultSessionId, structuredOutputJson: """{"done":true}""", sequence: 13, eventId: "e14"),
    ];

    private static TranscriptItemEvent MakeTranscriptItem(
        ulong seq,
        string itemId,
        string kind,
        bool isCompleted,
        string? text = null,
        string? toolCallId = null,
        string? toolName = null,
        string? toolInputJson = null,
        bool isError = false,
        string eventId = "evt") => new()
        {
            SessionId = DefaultSessionId,
            Sequence = seq,
            JournalEpoch = "j1",
            ItemId = itemId,
            Kind = kind,
            IsCompleted = isCompleted,
            Text = text,
            ToolCallId = toolCallId,
            ToolName = toolName,
            ToolInputJson = toolInputJson,
            IsError = isError,
            SourceTimestampUtc = BaseTime,
            PublishedAtUtc = BaseTime,
            EventId = eventId,
        };

    private static UsageObservedEvent MakeUsageEvent(ulong seq, string model, ulong input, ulong output, ulong cached, string eventId) => new()
    {
        SessionId = DefaultSessionId,
        Sequence = seq,
        JournalEpoch = "j1",
        TurnId = "turn-1",
        Model = model,
        InputTokens = input,
        OutputTokens = output,
        CacheReadTokens = cached,
        SourceTimestampUtc = BaseTime,
        PublishedAtUtc = BaseTime,
        EventId = eventId,
    };

    private static async Task AssertStreamingUpdatesAsync(List<ChatResponseUpdate> updates)
    {
        await Assert.That(updates.Count).IsEqualTo(11);
        await Assert.That(updates[0].Text).IsEqualTo("chunk-1");
        await Assert.That(updates[1].Text).IsEqualTo("full-text");
        await Assert.That(updates[2].Contents[0]).IsTypeOf<TextReasoningContent>();

        FunctionCallContent call1 = (FunctionCallContent)updates[3].Contents[0];
        await Assert.That(call1.Name).IsEqualTo("read_file");
        await Assert.That(call1.Arguments?.ContainsKey("path")).IsTrue();
        await Assert.That(((FunctionCallContent)updates[4].Contents[0]).Arguments).IsNull();
        await Assert.That(((FunctionCallContent)updates[5].Contents[0]).Arguments).IsNull();

        await Assert.That(((FunctionResultContent)updates[6].Contents[0]).Exception).IsNull();
        await Assert.That(((FunctionResultContent)updates[7].Contents[0]).Exception).IsNotNull();

        await Assert.That(updates[8].ModelId).IsEqualTo("reported-model");
        await Assert.That(((UsageContent)updates[8].Contents[0]).Details.CachedInputTokenCount).IsEqualTo(5L);
        await Assert.That(updates[9].ModelId).IsEqualTo("fallback-model");

        await Assert.That(updates[10].FinishReason).IsEqualTo(ChatFinishReason.Stop);
        await Assert.That(updates[10].AdditionalProperties?["structured_output_json"]).IsEqualTo("""{"done":true}""");
    }
}
