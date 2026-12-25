using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;
using AgentSdk.Mcp;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Mcp;
using AgentSdk.Nats.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M11McpTunnelAndMicroDiscoveryTests
{
    [Test]
    public async Task AddAgentNats_Registers_AotSafe_JsonContext_SerializerRegistry()
    {
        ServiceCollection services = new();
        services.AddAgentNats(opts =>
        {
            opts.Url = "nats://127.0.0.1:4222";
            opts.SubjectPrefix = "m11-di";
            opts.Storage = StreamStorage.Memory;
        });

        ServiceProvider provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            INatsSerializerRegistry registry = provider.GetRequiredService<INatsSerializerRegistry>();
            INatsConnection connection = provider.GetRequiredService<INatsConnection>();

            await Assert.That(registry).IsTypeOf<NatsJsonContextSerializerRegistry>();
            await Assert.That(connection.Opts.SerializerRegistry).IsSameReferenceAs(registry);
        }
    }

    [Test]
    public async Task McpTunnel_Unary_RoundTrips_InjectsHostSecret_And_Never_Leaks_Token()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connection = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, _) = NatsBrokerFixture.CreateIsolatedFabric(connection);
            string gatewayId = $"gw-{Guid.NewGuid():N}"[..10];
            string syntheticToken = "tok-" + "loopback-" + Guid.NewGuid().ToString("N");
            string syntheticSecret = "sk-" + "hostonly-" + "1234567890abcdef";
            string? capturedAuth = null;

            LoopbackHttpServer upstreamServer = new((method, path, auth, body) =>
            {
                capturedAuth = auth;
                return (200, "application/json", """{"jsonrpc":"2.0","id":1,"result":{"ok":true,"z":1,"a":2}}""");
            });
            await using (upstreamServer.ConfigureAwait(false))
            {
                await AssertUnaryRoundTripAsync(connection, subjects, gatewayId, syntheticToken, syntheticSecret, upstreamServer, () => capturedAuth)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task AssertUnaryRoundTripAsync(
        NatsConnection connection, SubjectRegistry subjects, string gatewayId, string syntheticToken,
        string syntheticSecret, LoopbackHttpServer upstreamServer, Func<string?> getCapturedAuth)
    {
        List<(string Subject, string Headers, string Body)> observed = [];
        INatsSub<byte[]> spy = await connection
            .SubscribeCoreAsync<byte[]>(subjects.McpRequestSubject(gatewayId, "echo"), serializer: NatsRawSerializer<byte[]>.Default)
            .ConfigureAwait(false);
        await using (spy.ConfigureAwait(false))
        {
            Task spyTask = CaptureObservedMessagesAsync(spy, observed);
            McpGatewayUpstream upstream = new()
            {
                Name = "echo",
                Endpoint = upstreamServer.BaseUri,
                Transport = McpTransportKind.StreamableHttp,
                CredentialHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "upstream-auth" },
            };
            StubCredentialResolver resolver = new(new Dictionary<string, string>(StringComparer.Ordinal) { ["upstream-auth"] = "Bearer " + syntheticSecret });
            McpGatewayOptions gwOptions = new() { AllowLoopbackUpstreams = true };
            NatsMcpTunnelResponder responder = new(connection, subjects, gatewayId,
                new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal) { ["echo"] = upstream }, resolver, gwOptions);
            await using (responder.ConfigureAwait(false))
            {
                await responder.StartAsync().ConfigureAwait(false);
                using HttpClient unusedClient = new(McpGateway.CreateSafeHttpHandler(gwOptions), disposeHandler: true);
                McpGateway gateway = new(unusedClient, credentialResolver: null, gwOptions, new NatsMcpGatewayTunnel(connection, subjects, gatewayId));
                DefaultHttpContext http = CreateJsonPostContext($"/mcp-gateway/{syntheticToken}/echo", syntheticToken, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
                await gateway.HandleAsync(http, upstream).ConfigureAwait(false);

                string responseBody = ReadHttpResponseBody(http);
                await Assert.That(http.Response.StatusCode).IsEqualTo(200);
                await Assert.That(responseBody).Contains("\"a\":2,\"ok\":true,\"z\":1");
                await Assert.That(responseBody).DoesNotContain(syntheticSecret);
                await Assert.That(getCapturedAuth()).IsEqualTo("Bearer " + syntheticSecret);
                await spy.UnsubscribeAsync().ConfigureAwait(false);
                await spyTask.ConfigureAwait(false);
                await Assert.That(observed.Count).IsEqualTo(1);
                await Assert.That(observed[0].Subject).DoesNotContain(syntheticToken);
                await Assert.That(observed[0].Headers).DoesNotContain(syntheticToken);
                await Assert.That(observed[0].Body).DoesNotContain(syntheticToken);
            }
        }
    }

    private static Task CaptureObservedMessagesAsync(INatsSub<byte[]> spy, List<(string Subject, string Headers, string Body)> observed) =>
        Task.Run(async () =>
        {
            await foreach (NatsMsg<byte[]> msg in spy.Msgs.ReadAllAsync().ConfigureAwait(false))
            {
                StringBuilder headerText = new();
                if (msg.Headers is not null)
                {
                    foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> kv in msg.Headers)
                    {
                        headerText.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
                    }
                }

                observed.Add((msg.Subject, headerText.ToString(), Encoding.UTF8.GetString(msg.Data ?? [])));
            }
        });

    [Test]
    public async Task McpTunnel_Streaming_Chunks_With_StopOnEmptyMsg_Eof()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connection = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, _) = NatsBrokerFixture.CreateIsolatedFabric(connection);
            string gatewayId = $"gw-{Guid.NewGuid():N}"[..10];
            string ssePayload = BuildMultiEventSsePayload(eventCount: 25);

            LoopbackHttpServer upstreamServer = new((_, _, _, _) =>
                (200, "text/event-stream", ssePayload));
            await using (upstreamServer.ConfigureAwait(false))
            {
                McpGatewayUpstream upstream = new()
                {
                    Name = "stream-echo",
                    Endpoint = upstreamServer.BaseUri,
                    Transport = McpTransportKind.StreamableHttp,
                };

                McpGatewayOptions gwOptions = new() { AllowLoopbackUpstreams = true };
                NatsMcpTunnelResponder responder = new(
                    connection, subjects, gatewayId,
                    new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal) { ["stream-echo"] = upstream },
                    credentialResolver: null, gwOptions, httpClient: null, maxChunkBytes: 128);
                await using (responder.ConfigureAwait(false))
                {
                    await responder.StartAsync().ConfigureAwait(false);
                    NatsMcpGatewayTunnel tunnel = new(
                        connection, subjects, gatewayId,
                        streamStartUpTimeout: TimeSpan.FromSeconds(5),
                        streamIdleTimeout: TimeSpan.FromSeconds(5));
                    List<McpTunnelResponse> frames = [];
                    await foreach (McpTunnelResponse frame in tunnel.SendStreamingAsync(new McpTunnelRequest
                    {
                        ServerName = "stream-echo",
                        HttpMethod = "GET",
                        Accept = "text/event-stream",
                    }).ConfigureAwait(false))
                    {
                        frames.Add(frame);
                    }

                    string combined = string.Concat(frames.Select(f => Encoding.UTF8.GetString(f.Body.Span)));
                    await Assert.That(frames.Count).IsGreaterThan(1);
                    await Assert.That(frames[0].StatusCode).IsEqualTo(200);
                    await Assert.That(frames[0].ContentType).Contains("text/event-stream");
                    await Assert.That(combined).IsEqualTo(ssePayload);
                }
            }
        }
    }

    [Test]
    public async Task McpTunnel_Enforces_DualSide_ToolFilters_And_Strips_ToolsList()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connection = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, _) = NatsBrokerFixture.CreateIsolatedFabric(connection);
            string gatewayId = $"gw-{Guid.NewGuid():N}"[..10];
            int upstreamHits = 0;

            LoopbackHttpServer upstreamServer = new((_, _, _, body) =>
            {
                Interlocked.Increment(ref upstreamHits);
                return (200, "application/json",
                    """{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"allowed_tool"},{"name":"host_denied"},{"name":"caller_denied"}]}}""");
            });
            await using (upstreamServer.ConfigureAwait(false))
            {
                await AssertDualSideFiltersAsync(connection, subjects, gatewayId, upstreamServer, () => Volatile.Read(ref upstreamHits))
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task AssertDualSideFiltersAsync(
        NatsConnection connection,
        SubjectRegistry subjects,
        string gatewayId,
        LoopbackHttpServer upstreamServer,
        Func<int> getUpstreamHits)
    {
        McpGatewayUpstream hostUpstream = new()
        {
            Name = "filtered",
            Endpoint = upstreamServer.BaseUri,
            ToolFilter = new McpGatewayFilter
            {
                DenyTools = new HashSet<string>(StringComparer.Ordinal) { "host_denied" },
            },
        };

        McpGatewayOptions gwOptions = new() { AllowLoopbackUpstreams = true };
        NatsMcpTunnelResponder responder = new(
            connection, subjects, gatewayId,
            new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal) { ["filtered"] = hostUpstream },
            credentialResolver: null, gwOptions);
        await using (responder.ConfigureAwait(false))
        {
            await responder.StartAsync().ConfigureAwait(false);
            NatsMcpGatewayTunnel tunnel = new(connection, subjects, gatewayId);

            McpTunnelResponse hostBlocked = await tunnel.SendUnaryAsync(new McpTunnelRequest
            {
                ServerName = "filtered",
                HttpMethod = "POST",
                ContentType = "application/json",
                Body = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"host_denied"}}"""),
                ToolFilter = null,
            }).ConfigureAwait(false);

            await Assert.That(hostBlocked.StatusCode).IsEqualTo(200);
            await Assert.That(Encoding.UTF8.GetString(hostBlocked.Body.Span)).Contains("-32601");
            await Assert.That(getUpstreamHits()).IsEqualTo(0);

            McpTunnelResponse listed = await tunnel.SendUnaryAsync(new McpTunnelRequest
            {
                ServerName = "filtered",
                HttpMethod = "POST",
                ContentType = "application/json",
                Body = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""),
                ToolFilter = new McpGatewayFilter
                {
                    DenyTools = new HashSet<string>(StringComparer.Ordinal) { "caller_denied" },
                },
            }).ConfigureAwait(false);

            string listJson = Encoding.UTF8.GetString(listed.Body.Span);
            await Assert.That(listJson).Contains("allowed_tool");
            await Assert.That(listJson).DoesNotContain("host_denied");
            await Assert.That(listJson).DoesNotContain("caller_denied");
            await Assert.That(getUpstreamHits()).IsEqualTo(1);
        }
    }

    [Test]
    public async Task McpTunnel_Blocks_Loopback_Ssrf_Smuggled_Query_And_Oversized_Body()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connection = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, _) = NatsBrokerFixture.CreateIsolatedFabric(connection);
            string gatewayId = $"gw-{Guid.NewGuid():N}"[..10];
            LoopbackHttpServer upstreamServer = new((_, _, _, _) =>
                (200, "application/json", """{"jsonrpc":"2.0","id":1,"result":{}}"""));
            await using (upstreamServer.ConfigureAwait(false))
            {
                McpGatewayUpstream upstream = new()
                {
                    Name = "ssrf",
                    Endpoint = upstreamServer.BaseUri,
                };

                McpGatewayOptions strictOptions = new() { AllowLoopbackUpstreams = false, MaxRequestBodyBytes = 256 };
                NatsMcpTunnelResponder responder = new(
                    connection, subjects, gatewayId,
                    new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal) { ["ssrf"] = upstream },
                    credentialResolver: null, strictOptions);
                await using (responder.ConfigureAwait(false))
                {
                    await responder.StartAsync().ConfigureAwait(false);
                    NatsMcpGatewayTunnel tunnel = new(connection, subjects, gatewayId, maxPayloadBytes: 256);

                    McpTunnelResponse ssrfBlocked = await tunnel.SendUnaryAsync(new McpTunnelRequest
                    {
                        ServerName = "ssrf",
                        HttpMethod = "POST",
                        ContentType = "application/json",
                        Body = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""),
                    }).ConfigureAwait(false);

                    await Assert.That(ssrfBlocked.StatusCode).IsEqualTo(502);
                    await Assert.That(Encoding.UTF8.GetString(ssrfBlocked.Body.Span)).Contains("disallowed IP");

                    McpTunnelResponse badQuery = await tunnel.SendUnaryAsync(new McpTunnelRequest
                    {
                        ServerName = "ssrf",
                        HttpMethod = "GET",
                        QueryString = "@evil.invalid/hijack",
                    }).ConfigureAwait(false);

                    await Assert.That(badQuery.StatusCode).IsEqualTo(400);

                    McpTunnelResponse oversized = await tunnel.SendUnaryAsync(new McpTunnelRequest
                    {
                        ServerName = "ssrf",
                        HttpMethod = "POST",
                        Body = new byte[512],
                    }).ConfigureAwait(false);

                    await Assert.That(oversized.StatusCode).IsEqualTo(413);
                }
            }
        }
    }

    [Test]
    public async Task McpTunnel_Redacts_Secrets_In_Responder_Exception_Messages()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connection = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, _) = NatsBrokerFixture.CreateIsolatedFabric(connection);
            string gatewayId = $"gw-{Guid.NewGuid():N}"[..10];
            string syntheticSecret = "tok" + "leak" + "9876543210abcdef";

            using HttpClient throwingClient = new(new ThrowingHandler($"Upstream failed with Bearer {syntheticSecret}"));
            McpGatewayUpstream upstream = new()
            {
                Name = "boom",
                Endpoint = new Uri("https://example.invalid/mcp"),
            };

            NatsMcpTunnelResponder responder = new(
                connection, subjects, gatewayId,
                new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal) { ["boom"] = upstream },
                credentialResolver: null, new McpGatewayOptions(), throwingClient);
            await using (responder.ConfigureAwait(false))
            {
                await responder.StartAsync().ConfigureAwait(false);
                NatsMcpGatewayTunnel tunnel = new(connection, subjects, gatewayId);
                McpTunnelResponse response = await tunnel.SendUnaryAsync(new McpTunnelRequest
                {
                    ServerName = "boom",
                    HttpMethod = "POST",
                    ContentType = "application/json",
                    Body = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""),
                }).ConfigureAwait(false);

                string body = Encoding.UTF8.GetString(response.Body.Span);
                await Assert.That(response.StatusCode).IsEqualTo(502);
                await Assert.That(body).DoesNotContain(syntheticSecret);
                await Assert.That(body).Contains("[REDACTED]");
            }
        }
    }

    [Test]
    public async Task NatsWorkerMicroService_Supports_SrvDiscovery_Stats_And_GracefulDrain()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection connection = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            bool workerADraining = false;
            NatsWorkerMicroService workerA = new(connection, new WorkerId("w-alpha"), "1.2.3", () => new WorkerMicroStats
            {
                ActiveSlots = 1,
                OwnedSessions = 4,
                Draining = workerADraining,
                OpenCircuits = 0,
                Os = "linux",
                Providers = ["claude"],
                Toolchains = ["dotnet-10"],
            });
            await using (workerA.ConfigureAwait(false))
            {
                NatsWorkerMicroService workerB = new(connection, new WorkerId("w-beta"), "1.2.3", () => new WorkerMicroStats
                {
                    ActiveSlots = 0,
                    OwnedSessions = 2,
                    Draining = false,
                    OpenCircuits = 1,
                    Os = "macos",
                    Providers = ["codex"],
                    Toolchains = ["dotnet-11"],
                });
                await using (workerB.ConfigureAwait(false))
                {
                    await AssertWorkerMicroDiscoveryAndDrainAsync(connection, workerA, workerB, () => workerADraining = true)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task AssertWorkerMicroDiscoveryAndDrainAsync(
        NatsConnection connection,
        NatsWorkerMicroService workerA,
        NatsWorkerMicroService workerB,
        Action markDraining)
    {
        await workerA.StartAsync().ConfigureAwait(false);
        await workerB.StartAsync().ConfigureAwait(false);
        await connection.PingAsync().ConfigureAwait(false);

        List<string> pingIds = await CollectServiceResponseIdsAsync(connection, "$SRV.PING.agentsdk-worker").ConfigureAwait(false);
        await Assert.That(pingIds).Contains(workerA.ServiceId!);
        await Assert.That(pingIds).Contains(workerB.ServiceId!);

        List<JsonObject> statsResponses = await CollectServiceJsonResponsesAsync(connection, $"$SRV.STATS.agentsdk-worker.{workerA.ServiceId}")
            .ConfigureAwait(false);
        WorkerMicroStats parsedStats = WorkerMicroStats.FromJsonNode(statsResponses[0]["endpoints"]?[0]?["data"]);
        await Assert.That(parsedStats.ActiveSlots).IsEqualTo(1);
        await Assert.That(parsedStats.OwnedSessions).IsEqualTo(4);
        await Assert.That(parsedStats.Draining).IsFalse();
        await Assert.That(parsedStats.Os).IsEqualTo("linux");
        await Assert.That(parsedStats.Providers).Contains("claude");

        NatsMsg<byte[]> beforeDrain = await connection
            .RequestAsync<byte[], byte[]>(workerA.EndpointSubject, [], headers: null,
                NatsRawSerializer<byte[]>.Default, NatsRawSerializer<byte[]>.Default,
                replyOpts: new NatsSubOpts { Timeout = TimeSpan.FromSeconds(5), ThrowIfNoResponders = true })
            .ConfigureAwait(false);
        await Assert.That(Encoding.UTF8.GetString(beforeDrain.Data ?? [])).Contains("\"owned_sessions\":4");

        await workerA.BeginDrainAsync().ConfigureAwait(false);
        markDraining();
        await Assert.That(workerA.IsDraining).IsTrue();
        await Assert.That(workerA.GetCurrentStats().Draining).IsTrue();
        await connection.PingAsync().ConfigureAwait(false);

        bool noResponders = false;
        try
        {
            await connection.RequestAsync<byte[], byte[]>(workerA.EndpointSubject, [], headers: null,
                NatsRawSerializer<byte[]>.Default, NatsRawSerializer<byte[]>.Default,
                replyOpts: new NatsSubOpts { Timeout = TimeSpan.FromMilliseconds(500), ThrowIfNoResponders = true })
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsNoReplyException or NatsNoRespondersException or OperationCanceledException)
        {
            noResponders = true;
        }

        await Assert.That(noResponders).IsTrue();
        List<JsonObject> infoResponses = await CollectServiceJsonResponsesAsync(connection, $"$SRV.INFO.agentsdk-worker.{workerB.ServiceId}")
            .ConfigureAwait(false);
        await Assert.That(infoResponses[0]["name"]?.GetValue<string>()).IsEqualTo("agentsdk-worker");
        await Assert.That(infoResponses[0]["version"]?.GetValue<string>()).IsEqualTo("1.2.3");
    }

    private static async Task<List<string>> CollectServiceResponseIdsAsync(INatsConnection connection, string subject)
    {
        List<JsonObject> payloads = await CollectServiceJsonResponsesAsync(connection, subject).ConfigureAwait(false);
        return payloads
            .Select(p => p["id"]?.GetValue<string>())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToList();
    }

    private static async Task<List<JsonObject>> CollectServiceJsonResponsesAsync(INatsConnection connection, string subject)
    {
        List<JsonObject> results = [];
        NatsSubOpts opts = new()
        {
            StartUpTimeout = TimeSpan.FromSeconds(2),
            IdleTimeout = TimeSpan.FromMilliseconds(400),
            Timeout = TimeSpan.FromSeconds(3),
        };

        await foreach (NatsMsg<byte[]> msg in connection.RequestManyAsync<byte[], byte[]>(
            subject,
            [],
            headers: null,
            NatsRawSerializer<byte[]>.Default,
            NatsRawSerializer<byte[]>.Default,
            replyOpts: opts).ConfigureAwait(false))
        {
            if (msg.Data is { Length: > 0 } bytes && JsonNode.Parse(bytes) is JsonObject obj)
            {
                results.Add(obj);
            }
        }

        return results;
    }

    private static DefaultHttpContext CreateJsonPostContext(string path, string token, string jsonBody)
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = path;
        ctx.Request.RouteValues["token"] = token;
        ctx.Request.ContentType = "application/json";
        byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.ContentLength = bytes.Length;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static string ReadHttpResponseBody(DefaultHttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        using StreamReader reader = new(ctx.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static string BuildMultiEventSsePayload(int eventCount)
    {
        StringBuilder builder = new();
        for (int i = 0; i < eventCount; i++)
        {
            builder.Append("data: {\"seq\":").Append(i).Append(",\"msg\":\"chunk-payload\"}\n\n");
        }

        return builder.ToString();
    }

    private sealed class StubCredentialResolver(IReadOnlyDictionary<string, string> secrets) : ICredentialResolver
    {
        public ValueTask<string?> ResolveSecretAsync(string key, CancellationToken ct = default) =>
            ValueTask.FromResult(secrets.TryGetValue(key, out string? value) ? value : null);
    }

    private sealed class ThrowingHandler(string message) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException(message);
    }

    private sealed class LoopbackHttpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Func<string, string, string?, string, (int Status, string ContentType, string Body)> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public LoopbackHttpServer(Func<string, string, string?, string, (int Status, string ContentType, string Body)> handler)
        {
            _handler = handler;
            (_listener, BaseUri) = StartListenerWithRetry();
            _loop = Task.Run(() => ServeAsync(_cts.Token));
        }

        private static (HttpListener Listener, Uri BaseUri) StartListenerWithRetry()
        {
            for (int attempt = 0; attempt < 16; attempt++)
            {
                int port = ReservePort();
                HttpListener listener = new();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    listener.Start();
                    return (listener, new Uri($"http://127.0.0.1:{port}/mcp"));
                }
                catch (Exception ex) when (ex is HttpListenerException or SocketException)
                {
                    CloseListenerQuietly(listener);
                    if (attempt == 15)
                    {
                        throw;
                    }
                }
            }

            throw new InvalidOperationException("Failed to bind loopback HttpListener.");
        }

        public Uri BaseUri { get; }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            CloseListenerQuietly(_listener);
            try
            {
#pragma warning disable VSTHRD003 // Awaiting background listener loop owned by this server during disposal.
                await _loop.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (Exception)
            {
                // Expected during listener shutdown.
            }

            _cts.Dispose();
        }

        private static void CloseListenerQuietly(HttpListener listener)
        {
            try
            {
                listener.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Known macOS HttpEndPointManager race when tearing down a closing listener prefix.
            }
        }

        private async Task ServeAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                using StreamReader reader = new(ctx.Request.InputStream, Encoding.UTF8);
                string body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                (int status, string contentType, string responseBody) = _handler(
                    ctx.Request.HttpMethod,
                    ctx.Request.Url?.PathAndQuery ?? "/",
                    ctx.Request.Headers["Authorization"],
                    body);

                byte[] payload = Encoding.UTF8.GetBytes(responseBody);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = contentType;
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload, ct).ConfigureAwait(false);
                ctx.Response.OutputStream.Close();
            }
        }

        private static int ReservePort()
        {
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
