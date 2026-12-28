using System.Net;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;
using AgentSdk.Session.Storage;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class WorkerMcpServerTests
{
    [Test]
    public async Task Loopback_Server_Enforces_Protocol_Methods_Sorting_And_Token_Revocation()
    {
        InMemoryArtifactStore artifactStore = new();
        StubHandlers handlers = new();
        CustomEchoTool customTool = new();

        WorkerMcpServer server = new(
            artifactStore: artifactStore,
            collaborationHandler: handlers,
            subagentHandler: handlers,
            humanGateHandler: handlers,
            behaviorHandler: handlers);

        try
        {
            await server.StartAsync().ConfigureAwait(false);
            await Assert.That(server.BaseUri).IsNotNull();
            await Assert.That(server.BaseUri!.Host).IsEqualTo("127.0.0.1");

            await VerifyProtocolAndSortingAsync(server, handlers, customTool).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifyProtocolAndSortingAsync(
        WorkerMcpServer server,
        StubHandlers handlers,
        CustomEchoTool customTool)
    {
        SessionMcpBinding binding = RegisterAllPacks(server, "sess-mcp-1", "run-mcp-1", customTool);
        using HttpClient client = new();

        using HttpResponseMessage getResp = await client.GetAsync(binding.WorkerMcpUri).ConfigureAwait(false);
        await Assert.That(getResp.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);

        using HttpResponseMessage deleteResp = await client.DeleteAsync(binding.WorkerMcpUri).ConfigureAwait(false);
        await Assert.That(deleteResp.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        using HttpResponseMessage initResp = await PostJsonAsync(
            client, binding.WorkerMcpUri, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""").ConfigureAwait(false);
        await Assert.That(initResp.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(initResp.Headers.GetValues("MCP-Protocol-Version").Single()).IsEqualTo(WorkerMcpServer.ProtocolVersion);

        string listBody1 = await PostRpcTextAsync(client, binding.WorkerMcpUri, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""").ConfigureAwait(false);
        string listBody2 = await PostRpcTextAsync(client, binding.WorkerMcpUri, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""").ConfigureAwait(false);
        await Assert.That(listBody1).IsEqualTo(listBody2);
        await VerifyToolsListSortedAsync(listBody1).ConfigureAwait(false);

        await Assert.That(server.RevokeSession(binding.Token)).IsTrue();
        using HttpResponseMessage revokedResp = await PostJsonAsync(
            client, binding.WorkerMcpUri, """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""").ConfigureAwait(false);
        await Assert.That(revokedResp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private static async Task VerifyToolsListSortedAsync(string listBody)
    {
        using JsonDocument doc = JsonDocument.Parse(listBody);
        List<string> names = [.. doc.RootElement
            .GetProperty("result")
            .GetProperty("tools")
            .EnumerateArray()
            .Select(static t => t.GetProperty("name").GetString()!)];

        List<string> sorted = [.. names.OrderBy(static n => n, StringComparer.Ordinal)];
        await Assert.That(names.SequenceEqual(sorted, StringComparer.Ordinal)).IsTrue();
        await Assert.That(names).Contains("send_message");
        await Assert.That(names).Contains("read_inbox");
        await Assert.That(names).Contains("spawn_subagent");
        await Assert.That(names).Contains("fork_subagent");
        await Assert.That(names).Contains("spawn_parallel");
        await Assert.That(names).Contains("await_subagents");
        await Assert.That(names).Contains("ask_human");
        await Assert.That(names).Contains("submit_plan");
        await Assert.That(names).Contains("request_approval");
        await Assert.That(names).Contains("choose_branch");
        await Assert.That(names).Contains("write_artifact");
        await Assert.That(names).Contains("read_artifact");
        await Assert.That(names).Contains("list_artifacts");
        await Assert.That(names).Contains("zeta_echo");
    }

    private static SessionMcpBinding RegisterAllPacks(
        WorkerMcpServer server,
        string sessionId,
        string runId,
        CustomEchoTool customTool) => server.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = new SessionId(sessionId),
            RunId = new RunId(runId),
            AgentSlug = "orchestrator",
            GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal)
        {
            WorkerMcpServer.CollaborationPack,
            WorkerMcpServer.SubagentsPack,
            WorkerMcpServer.HumanGatesPack,
            WorkerMcpServer.BehaviorTreePack,
            WorkerMcpServer.ArtifactsPack,
            WorkerMcpServer.CustomPack,
        },
            CustomTools = [customTool],
        });

    [Test]
    public async Task All_Six_Tool_Packs_Execute_And_Yield_Tools_Emit_YieldWait_And_Plan_Artifact()
    {
        InMemoryArtifactStore artifactStore = new();
        StubHandlers handlers = new();
        CustomEchoTool customTool = new();

        WorkerMcpServer server = new(
            artifactStore: artifactStore,
            collaborationHandler: handlers,
            subagentHandler: handlers,
            humanGateHandler: handlers,
            behaviorHandler: handlers);

        try
        {
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = RegisterAllPacks(server, "sess-packs-1", "run-packs-1", customTool);
            using HttpClient client = new();

            await VerifyCollaborationAndSubagentPacksAsync(client, binding.WorkerMcpUri).ConfigureAwait(false);
            await VerifyHumanGatesPackAsync(client, binding.WorkerMcpUri, artifactStore).ConfigureAwait(false);
            await VerifyBehaviorTreeArtifactsAndCustomPacksAsync(client, binding.WorkerMcpUri).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifyCollaborationAndSubagentPacksAsync(HttpClient client, Uri uri)
    {
        string sendMsgText = await CallToolTextAsync(
            client, uri, "send_message", """{"to":"reviewer","content":"hello","urgent":true}""").ConfigureAwait(false);
        await Assert.That(sendMsgText).Contains("\"messageId\":\"msg-1\"");
        string inboxText = await CallToolTextAsync(client, uri, "read_inbox", "{}").ConfigureAwait(false);
        await Assert.That(inboxText).Contains("ping");

        string spawnText = await CallToolTextAsync(
            client, uri, "spawn_subagent", """{"agent":"scout","brief":"find files"}""").ConfigureAwait(false);
        await Assert.That(spawnText).Contains("\"childRunId\":\"run-child-1\"");

        string forkText = await CallToolTextAsync(
            client, uri, "fork_subagent", """{"branchName":"exp","taskPrompt":"try alt"}""").ConfigureAwait(false);
        await Assert.That(forkText).Contains("\"childSessionId\":\"sess-fork-1\"");

        string parallelText = await CallToolTextAsync(
            client, uri, "spawn_parallel", """{"joinPolicy":"all","tasks":[{"agent":"scout","brief":"one"}]}""").ConfigureAwait(false);
        await Assert.That(parallelText).Contains("\"groupId\":\"grp-1\"");

        string awaitText = await CallToolTextAsync(
            client, uri, "await_subagents", """{"childIds":["c-1"]}""").ConfigureAwait(false);
        await Assert.That(awaitText).StartsWith(WorkerMcpServer.YieldWaitPrefix);
    }

    private static async Task VerifyHumanGatesPackAsync(HttpClient client, Uri uri, InMemoryArtifactStore artifactStore)
    {
        string askText = await CallToolTextAsync(
            client, uri, "ask_human", """{"question":"Proceed?","options":[{"id":"yes","label":"Yes"}]}""").ConfigureAwait(false);
        await Assert.That(askText).StartsWith(WorkerMcpServer.YieldWaitPrefix);

        string planText = await CallToolTextAsync(
            client, uri, "submit_plan",
            """{"title":"Plan A","planMarkdown":"# Plan A\nStep 1","taskDagJson":"{\"steps\":1}"}""").ConfigureAwait(false);
        await Assert.That(planText).StartsWith(WorkerMcpServer.YieldWaitPrefix);

        ArtifactEntry? planArtifact = await artifactStore.ReadAsync("run-packs-1", "PLAN.md").ConfigureAwait(false);
        await Assert.That(planArtifact).IsNotNull();
        await Assert.That(planArtifact!.Content).IsEqualTo("# Plan A\nStep 1");

        ArtifactEntry? dagArtifact = await artifactStore.ReadAsync("run-packs-1", "TASK_DAG.json").ConfigureAwait(false);
        await Assert.That(dagArtifact).IsNotNull();
        await Assert.That(dagArtifact!.Content).Contains("\"steps\":1");

        string approvalText = await CallToolTextAsync(
            client, uri, "request_approval", """{"action":"deploy","detailsJson":"{\"env\":\"staging\"}"}""").ConfigureAwait(false);
        await Assert.That(approvalText).StartsWith(WorkerMcpServer.YieldWaitPrefix);
    }

    private static async Task VerifyBehaviorTreeArtifactsAndCustomPacksAsync(HttpClient client, Uri uri)
    {
        string transitionText = await CallToolTextAsync(
            client, uri, "choose_branch", """{"cue":"NEXT"}""").ConfigureAwait(false);
        await Assert.That(transitionText).Contains("\"nextSummary\":\"Review\"");

        string writeText = await CallToolTextAsync(
            client, uri, "write_artifact", """{"name":"notes.txt","contentType":"text/plain","content":"artifact body"}""").ConfigureAwait(false);
        await Assert.That(writeText).Contains("\"sha256\"");

        string readText = await CallToolTextAsync(
            client, uri, "read_artifact", """{"name":"notes.txt"}""").ConfigureAwait(false);
        await Assert.That(readText).Contains("artifact body");

        string listText = await CallToolTextAsync(client, uri, "list_artifacts", "{}").ConfigureAwait(false);
        await Assert.That(listText).Contains("notes.txt");
        await Assert.That(listText).Contains("PLAN.md");

        string customText = await CallToolTextAsync(
            client, uri, "zeta_echo", """{"b":2,"a":1}""").ConfigureAwait(false);
        await Assert.That(customText).IsEqualTo("""{"a":1,"b":2}""");
    }

    [Test]
    public async Task Calling_Ungranted_Tool_Returns_MethodNotFound_Error()
    {
        WorkerMcpServer server = new();
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-limited"),
                GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal) { WorkerMcpServer.ArtifactsPack },
            });

            using HttpClient client = new();
            string body = await PostRpcTextAsync(
                client,
                binding.WorkerMcpUri,
                """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"ask_human","arguments":{"question":"hi"}}}""").ConfigureAwait(false);

            using JsonDocument doc = JsonDocument.Parse(body);
            await Assert.That(doc.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task StreamableHttp_Accept_Sse_And_Official_McpClient_Work_EndToEnd()
    {
        CustomEchoTool customTool = new();
        WorkerMcpServer server = new(artifactStore: new InMemoryArtifactStore(), collaborationHandler: new StubHandlers());
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = RegisterAllPacks(server, "sess-sdk-client", "run-sdk-client", customTool);

            await VerifyStreamableHttpDualAcceptAsync(binding.WorkerMcpUri).ConfigureAwait(false);
            await VerifyOfficialMcpClientAsync(binding.WorkerMcpUri).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifyStreamableHttpDualAcceptAsync(Uri workerUri)
    {
        using HttpClient client = new();
        using HttpRequestMessage request = new(HttpMethod.Post, workerUri)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":21,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

        using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("MCP-Protocol-Version").Single()).IsEqualTo(WorkerMcpServer.ProtocolVersion);

        string payloadJson = await ReadRpcPayloadFromResponseAsync(response).ConfigureAwait(false);
        await VerifyToolsListSortedAsync(payloadJson).ConfigureAwait(false);

        using HttpRequestMessage callRequest = new(HttpMethod.Post, workerUri)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":22,"method":"tools/call","params":{"name":"zeta_echo","arguments":{"b":2,"a":1}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        callRequest.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

        using HttpResponseMessage callResponse = await client.SendAsync(callRequest).ConfigureAwait(false);
        await Assert.That(callResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        string callPayload = await ReadRpcPayloadFromResponseAsync(callResponse).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(callPayload);
        string echoed = doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        await Assert.That(echoed).IsEqualTo("""{"a":1,"b":2}""");
    }

    private static async Task VerifyOfficialMcpClientAsync(Uri workerUri)
    {
        HttpClientTransport transport = new(new HttpClientTransportOptions
        {
            Endpoint = workerUri,
            Name = "worker-test",
        });

        McpClient client = await McpClient.CreateAsync(transport).ConfigureAwait(false);
        try
        {
            IList<McpClientTool> tools = await client.ListToolsAsync().ConfigureAwait(false);
            List<string> names = [.. tools.Select(static t => t.Name)];
            List<string> sorted = [.. names.OrderBy(static n => n, StringComparer.Ordinal)];
            await Assert.That(names.SequenceEqual(sorted, StringComparer.Ordinal)).IsTrue();
            await Assert.That(names).Contains("zeta_echo");

            CallToolResult callResult = await client
                .CallToolAsync("zeta_echo", new Dictionary<string, object?>(StringComparer.Ordinal) { ["b"] = 2, ["a"] = 1 })
                .ConfigureAwait(false);
            await Assert.That(callResult.IsError ?? false).IsFalse();
            TextContentBlock textBlock = (TextContentBlock)callResult.Content[0];
            await Assert.That(textBlock.Text).IsEqualTo("""{"a":1,"b":2}""");
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Multimodal_Tool_Result_Emits_Text_And_Image_Blocks_Over_Loopback_And_Validates_Input()
    {
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        string expectedBase64 = Convert.ToBase64String(pngBytes);

        await Assert.That(() => McpContentBlock.FromImage(ReadOnlySpan<byte>.Empty, "image/png")).Throws<ArgumentException>();
        await Assert.That(() => McpContentBlock.FromImage(Array.Empty<byte>(), "image/png")).Throws<ArgumentException>();
        await Assert.That(() => McpContentBlock.FromImage(pngBytes, " ")).Throws<ArgumentException>();
        await Assert.That(() => McpContentBlock.FromImageBase64("", "image/png")).Throws<ArgumentException>();

        McpToolCallResult imageOnly = McpToolCallResult.Image(pngBytes, "image/png");
        await Assert.That(imageOnly.Content).IsEqualTo(string.Empty);
        await Assert.That(imageOnly.Blocks).IsNotNull();
        await Assert.That(imageOnly.Blocks!.Count).IsEqualTo(1);
        await Assert.That(imageOnly.Blocks[0].Kind).IsEqualTo(McpContentKind.Image);
        await Assert.That(imageOnly.Blocks[0].Base64Data).IsEqualTo(expectedBase64);

        McpToolCallResult imageWithCaption = McpToolCallResult.ImageBase64(expectedBase64, "image/png", captionText: "snap");
        await Assert.That(imageWithCaption.Content).IsEqualTo("snap");
        await Assert.That(imageWithCaption.Blocks!.Count).IsEqualTo(2);

        WorkerMcpServer server = new();
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-multimodal"),
                GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal) { WorkerMcpServer.CustomPack },
                CustomTools = [new MultimodalPreviewTool(pngBytes)],
            });

            await VerifyMultimodalToolOverClientAsync(binding.WorkerMcpUri, pngBytes).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifyMultimodalToolOverClientAsync(Uri workerUri, byte[] expectedBytes)
    {
        HttpClientTransport transport = new(new HttpClientTransportOptions
        {
            Endpoint = workerUri,
            Name = "multimodal-test",
        });

        McpClient client = await McpClient.CreateAsync(transport).ConfigureAwait(false);
        try
        {
            IList<McpClientTool> tools = await client.ListToolsAsync().ConfigureAwait(false);
            McpClientTool preview = tools.Single(static t => string.Equals(t.Name, "render_preview", StringComparison.Ordinal));
            await Assert.That(preview.ProtocolTool.Annotations).IsNotNull();
            await Assert.That(preview.ProtocolTool.Annotations!.Title).IsEqualTo("Render Preview");
            await Assert.That(preview.ProtocolTool.Annotations.ReadOnlyHint).IsTrue();
            await Assert.That(preview.ProtocolTool.Annotations.DestructiveHint).IsFalse();

            CallToolResult callResult = await client.CallToolAsync("render_preview").ConfigureAwait(false);
            await Assert.That(callResult.IsError ?? false).IsFalse();
            await Assert.That(callResult.Content.Count).IsEqualTo(2);

            TextContentBlock textBlock = (TextContentBlock)callResult.Content[0];
            await Assert.That(textBlock.Text).IsEqualTo("""{"a":1,"b":2}""");

            ImageContentBlock imageBlock = (ImageContentBlock)callResult.Content[1];
            await Assert.That(imageBlock.MimeType).IsEqualTo("image/png");
            await Assert.That(imageBlock.DecodedData.ToArray().SequenceEqual(expectedBytes)).IsTrue();
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Named_Custom_Mcp_Servers_Expose_Isolated_Endpoints_Auth_And_Validation()
    {
        WorkerMcpServer server = new();
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            await VerifyCustomServerRegistrationValidationAsync(server).ConfigureAwait(false);

            byte[] pngBytes = [1, 2, 3, 4];
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-custom-servers"),
                GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal) { WorkerMcpServer.ArtifactsPack, WorkerMcpServer.CustomPack },
                CustomTools = [new CustomEchoTool()],
                UpstreamServers = [new McpGatewayUpstream { Name = "gh", Endpoint = new Uri("https://example.invalid/mcp") }],
                CustomServers =
                [
                    new NamedCustomMcpServer
                    {
                        Name = "media tools",
                        AlwaysLoad = true,
                        Tools = [new MultimodalPreviewTool(pngBytes)],
                    },
                    new NamedCustomMcpServer
                    {
                        Name = "math",
                        Tools = [new ConstantTool("add_one", "Adds one.", "2")],
                    },
                ],
            });

            await Assert.That(binding.CustomServerUris.Count).IsEqualTo(2);
            Uri mediaUri = binding.CustomServerUris["media tools"];
            Uri mathUri = binding.CustomServerUris["math"];
            await Assert.That(mediaUri.AbsolutePath).IsEqualTo($"/mcp-custom/{binding.Token}/media%20tools");

            await VerifyCustomServerIsolationAndAuthAsync(server, binding, mediaUri, mathUri, pngBytes).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifyCustomServerRegistrationValidationAsync(WorkerMcpServer server)
    {
        SessionId sid = new("sess-val");
        await Assert.That(() => server.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = sid,
            CustomServers = [new NamedCustomMcpServer { Name = " " }],
        })).Throws<ArgumentException>();
        await Assert.That(() => server.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = sid,
            CustomServers = [new NamedCustomMcpServer { Name = "agentsdk-worker" }],
        })).Throws<ArgumentException>();
        await Assert.That(() => server.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = sid,
            CustomServers =
            [
                new NamedCustomMcpServer { Name = "dup" },
                new NamedCustomMcpServer { Name = "dup" },
            ],
        })).Throws<ArgumentException>();
        await Assert.That(() => server.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = sid,
            UpstreamServers = [new McpGatewayUpstream { Name = "gh", Endpoint = new Uri("https://example.invalid/mcp") }],
            CustomServers = [new NamedCustomMcpServer { Name = "gh" }],
        })).Throws<ArgumentException>();
    }

    private static async Task VerifyCustomServerIsolationAndAuthAsync(
        WorkerMcpServer server,
        SessionMcpBinding binding,
        Uri mediaUri,
        Uri mathUri,
        byte[] expectedBytes)
    {
        using HttpClient http = new();
        Uri missingServerUri = new(server.BaseUri!, $"mcp-custom/{binding.Token}/does-not-exist");
        Uri badTokenUri = new(server.BaseUri!, "mcp-custom/bad-token/does-not-exist");

        using HttpResponseMessage badTokenResp = await PostJsonAsync(
            http, badTokenUri, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""").ConfigureAwait(false);
        await Assert.That(badTokenResp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        using HttpResponseMessage missingResp = await PostJsonAsync(
            http, missingServerUri, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""").ConfigureAwait(false);
        await Assert.That(missingResp.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        string mathList = await PostRpcTextAsync(http, mathUri, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""").ConfigureAwait(false);
        using (JsonDocument mathDoc = JsonDocument.Parse(mathList))
        {
            string[] mathNames = [.. mathDoc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(static t => t.GetProperty("name").GetString()!)];
            await Assert.That(mathNames).IsEquivalentTo(["add_one"]);
        }

        string crossCall = await PostRpcTextAsync(
            http,
            mediaUri,
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"add_one","arguments":{}}}""").ConfigureAwait(false);
        using (JsonDocument crossDoc = JsonDocument.Parse(crossCall))
        {
            await Assert.That(crossDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        }

        await VerifyMultimodalToolOverClientAsync(mediaUri, expectedBytes).ConfigureAwait(false);

        await Assert.That(server.RevokeSession(binding.Token)).IsTrue();
        using HttpResponseMessage revokedResp = await PostJsonAsync(
            http, mediaUri, """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""").ConfigureAwait(false);
        await Assert.That(revokedResp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private static async Task<string> ReadRpcPayloadFromResponseAsync(HttpResponseMessage response)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            using Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            string? lastData = null;
            IAsyncEnumerator<SseItem<string>> enumerator = SseParser.Create(stream).EnumerateAsync().GetAsyncEnumerator();
            try
            {
                while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    if (!string.IsNullOrWhiteSpace(enumerator.Current.Data))
                    {
                        lastData = enumerator.Current.Data;
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            return lastData ?? string.Empty;
        }

        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static async Task<string> CallToolTextAsync(HttpClient client, Uri uri, string toolName, string argsJson)
    {
        string payload = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{{\"name\":\"{toolName}\",\"arguments\":{argsJson}}}}}";
        string body = await PostRpcTextAsync(client, uri, payload).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement result = doc.RootElement.GetProperty("result");
        await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static async Task<string> PostRpcTextAsync(HttpClient client, Uri uri, string json)
    {
        using HttpResponseMessage response = await PostJsonAsync(client, uri, json).ConfigureAwait(false);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, Uri uri, string json)
    {
        using StringContent content = new(json, Encoding.UTF8, "application/json");
        return await client.PostAsync(uri, content).ConfigureAwait(false);
    }

    private sealed class CustomEchoTool : ICustomMcpTool
    {
        public string Name => "zeta_echo";
        public string Description => "Echoes input JSON.";
        public string InputSchemaJson => """{"type":"object"}""";

        public Task<McpToolCallResult> ExecuteAsync(SessionId sessionId, string argumentsJson, CancellationToken ct = default)
            => Task.FromResult(McpToolCallResult.Text(argumentsJson));
    }

    private sealed class MultimodalPreviewTool(byte[] imageBytes) : ICustomMcpTool
    {
        private static readonly McpToolAnnotations s_annotations = new(
            Title: "Render Preview",
            ReadOnlyHint: true,
            DestructiveHint: false);

        public string Name => "render_preview";
        public string Description => "Returns JSON metadata and a PNG preview.";
        public string InputSchemaJson => """{"type":"object"}""";
        public McpToolAnnotations? Annotations => s_annotations;

        public Task<McpToolCallResult> ExecuteAsync(SessionId sessionId, string argumentsJson, CancellationToken ct = default) =>
            Task.FromResult(McpToolCallResult.FromBlocks(
            [
                McpContentBlock.FromText("""{"b":2,"a":1}"""),
                McpContentBlock.FromImage(imageBytes, "image/png"),
            ]));
    }

    private sealed class ConstantTool(string name, string description, string output) : ICustomMcpTool
    {
        public string Name => name;
        public string Description => description;
        public string InputSchemaJson => """{"type":"object"}""";

        public Task<McpToolCallResult> ExecuteAsync(SessionId sessionId, string argumentsJson, CancellationToken ct = default) =>
            Task.FromResult(McpToolCallResult.Text(output));
    }

    private sealed class StubHandlers :
        ICollaborationBusHandler,
        ISubagentBusHandler,
        IHumanGateBusHandler,
        IBehaviorDecisionHandler
    {
        private static readonly DateTimeOffset FixedTime = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        public Task<CollaborationMessageResult> SendMessageAsync(
            SessionId fromSession,
            string recipient,
            string content,
            bool urgent,
            CancellationToken ct = default)
            => Task.FromResult(new CollaborationMessageResult("sent", "msg-1", 4));

        public Task<IReadOnlyList<InboxMessageItem>> ReadInboxAsync(SessionId sessionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<InboxMessageItem>>(
                [new InboxMessageItem("m-1", "peer", FixedTime, 1, "ping")]);

        public Task<SpawnSubagentResult> SpawnSubagentAsync(
            SessionId parentSessionId,
            SpawnSubagentRequest request,
            CancellationToken ct = default)
            => Task.FromResult(new SpawnSubagentResult("run-child-1", "sess-child-1"));

        public Task<ForkSubagentResult> ForkSubagentAsync(
            SessionId parentSessionId,
            string branchName,
            string taskPrompt,
            CancellationToken ct = default)
            => Task.FromResult(new ForkSubagentResult("sess-fork-1"));

        public Task<ParallelSpawnResult> SpawnParallelAsync(
            SessionId parentSessionId,
            IReadOnlyList<ParallelTaskSpec> tasks,
            string joinPolicy,
            int? quorum,
            CancellationToken ct = default)
            => Task.FromResult(new ParallelSpawnResult("grp-1", ["c-1"]));

        public Task<string> AwaitSubagentsAsync(
            SessionId parentSessionId,
            IReadOnlyList<string> childIds,
            CancellationToken ct = default)
            => Task.FromResult("Waiting for children.");

        public Task<HumanGateYieldResult> AskHumanAsync(
            SessionId sessionId,
            string question,
            IReadOnlyList<HumanQuestionOption>? options,
            bool allowFreeText,
            CancellationToken ct = default)
            => Task.FromResult(new HumanGateYieldResult("int-ask", "Pending reply."));

        public Task<HumanGateYieldResult> SubmitPlanAsync(
            SessionId sessionId,
            string title,
            string planMarkdown,
            string? taskDagJson,
            CancellationToken ct = default)
            => Task.FromResult(new HumanGateYieldResult("int-plan", "Pending plan approval."));

        public Task<HumanGateYieldResult> RequestApprovalAsync(
            SessionId sessionId,
            string action,
            string detailsJson,
            CancellationToken ct = default)
            => Task.FromResult(new HumanGateYieldResult("int-appr", "Pending approval."));

        public Task<BehaviorDecisionResult> ChooseBranchAsync(
            SessionId sessionId,
            string cue,
            string? payloadJson,
            CancellationToken ct = default)
            => Task.FromResult(new BehaviorDecisionResult(Accepted: true, NextSummary: "Review"));
    }
}
