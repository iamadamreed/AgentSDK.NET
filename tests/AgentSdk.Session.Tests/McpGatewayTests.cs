using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;
using AgentSdk.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class McpGatewayTests
{
    [Test]
    public async Task Gateway_Injects_Secret_Headers_InMemory_And_Enforces_Tool_Filter()
    {
        ConcurrentQueue<(string Path, string? Auth, string? ApiKey, string Body)> received = new();
        WebApplication upstreamApp = CreateRecordingUpstreamApp(received);
        InMemoryCredentialResolver credentials = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vault/auth"] = "Bearer s3cr3t-token",
            ["vault/key"] = "key-xyz",
        });
        WorkerMcpServer server = new(
            credentialResolver: credentials,
            gatewayOptions: new McpGatewayOptions { AllowLoopbackUpstreams = true });

        try
        {
            Uri upstreamBase = await StartAppAsync(upstreamApp).ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = RegisterFilteredUpstream(server, new Uri(upstreamBase, "mcp"));
            Uri gatewayUri = binding.GatewayUris["upstream"];
            using HttpClient client = new();

            string listBody = await PostRpcAsync(client, gatewayUri, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""").ConfigureAwait(false);
            await Assert.That(listBody).DoesNotContain("s3cr3t-token");
            await Assert.That(listBody).DoesNotContain("key-xyz");
            using (JsonDocument doc = JsonDocument.Parse(listBody))
            {
                List<string> tools = [.. doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Select(static t => t.GetProperty("name").GetString()!)];
                await Assert.That(tools.SequenceEqual(["alpha_search", "zeta_read"], StringComparer.Ordinal)).IsTrue();
            }

            await Assert.That(received.TryDequeue(out var listCall)).IsTrue();
            await Assert.That(listCall.Auth).IsEqualTo("Bearer s3cr3t-token");
            await Assert.That(listCall.ApiKey).IsEqualTo("key-xyz");

            string blockedBody = await PostRpcAsync(
                client, gatewayUri, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"danger_delete","arguments":{}}}""").ConfigureAwait(false);
            using (JsonDocument doc = JsonDocument.Parse(blockedBody))
            {
                await Assert.That(doc.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
            }

            await Assert.That(received.IsEmpty).IsTrue();

            string allowedBody = await PostRpcAsync(
                client, gatewayUri, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"alpha_search","arguments":{}}}""").ConfigureAwait(false);
            await Assert.That(allowedBody).Contains("\"isError\":false");
            await Assert.That(received.TryDequeue(out var allowedCall)).IsTrue();
            await Assert.That(allowedCall.Auth).IsEqualTo("Bearer s3cr3t-token");
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await StopAndDisposeAppAsync(upstreamApp).ConfigureAwait(false);
        }
    }

    private static WebApplication CreateRecordingUpstreamApp(
        ConcurrentQueue<(string Path, string? Auth, string? ApiKey, string Body)> received) =>
        CreateLoopbackApp(app =>
        {
            app.MapPost("/mcp", async (HttpContext ctx) =>
            {
                using StreamReader reader = new(ctx.Request.Body, Encoding.UTF8);
                string body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
                received.Enqueue((
                    ctx.Request.Path.Value ?? string.Empty,
                    ctx.Request.Headers.Authorization.ToString(),
                    ctx.Request.Headers["X-Api-Key"].ToString(),
                    body));

                using JsonDocument doc = JsonDocument.Parse(body);
                string method = doc.RootElement.GetProperty("method").GetString()!;
                string idRaw = doc.RootElement.GetProperty("id").GetRawText();

                ctx.Response.ContentType = "application/json";
                if (string.Equals(method, "tools/list", StringComparison.Ordinal))
                {
                    string response = $$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"tools":[{"name":"zeta_read","description":"read"},{"name":"danger_delete","description":"delete"},{"name":"alpha_search","description":"search"},{"name":"other_tool","description":"other"}]}}""";
                    await ctx.Response.WriteAsync(response, ctx.RequestAborted).ConfigureAwait(false);
                    return;
                }

                string ok = $$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"content":[{"type":"text","text":"ok"}],"isError":false}}""";
                await ctx.Response.WriteAsync(ok, ctx.RequestAborted).ConfigureAwait(false);
            });
        });

    private static SessionMcpBinding RegisterFilteredUpstream(WorkerMcpServer server, Uri endpoint) =>
        server.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = new SessionId("sess-gw-1"),
            UpstreamServers =
            [
                new McpGatewayUpstream
                {
                    Name = "upstream",
                    Transport = McpTransportKind.StreamableHttp,
                    Endpoint = endpoint,
                    CredentialHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["Authorization"] = "vault/auth",
                        ["X-Api-Key"] = "vault/key",
                    },
                    ToolFilter = new McpGatewayFilter
                    {
                        AllowTools = new HashSet<string>(StringComparer.Ordinal) { "zeta_read", "alpha_search", "danger_delete" },
                        DenyTools = new HashSet<string>(StringComparer.Ordinal) { "danger_delete" },
                    },
                },
            ],
        });

    [Test]
    public async Task Gateway_Bridges_Real_Loopback_Legacy_Sse_Upstream_To_Streamable_Http()
    {
        string? observedAuth = null;
        WebApplication sseUpstream = CreateLegacySseUpstreamApp(auth => observedAuth = auth);
        InMemoryCredentialResolver credentials = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sse/token"] = "Bearer legacy-secret",
        });
        WorkerMcpServer server = new(
            credentialResolver: credentials,
            gatewayOptions: new McpGatewayOptions { AllowLoopbackUpstreams = true });

        try
        {
            Uri sseBase = await StartAppAsync(sseUpstream).ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);

            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-sse-1"),
                UpstreamServers =
                [
                    new McpGatewayUpstream
                    {
                        Name = "legacy-sse",
                        Transport = McpTransportKind.LegacySse,
                        Endpoint = new Uri(sseBase, "sse"),
                        CredentialHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = "sse/token" },
                    },
                ],
            });

            using HttpClient client = new();
            string response = await PostRpcAsync(
                client, binding.GatewayUris["legacy-sse"], """{"jsonrpc":"2.0","id":7,"method":"tools/list"}""").ConfigureAwait(false);
            await Assert.That(observedAuth).IsEqualTo("Bearer legacy-secret");

            using JsonDocument doc = JsonDocument.Parse(response);
            List<string> toolNames = [.. doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(static t => t.GetProperty("name").GetString()!)];
            await Assert.That(toolNames.SequenceEqual(["sse_a", "sse_b"], StringComparer.Ordinal)).IsTrue();
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await StopAndDisposeAppAsync(sseUpstream).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Gateway_SseParser_Handles_Ping_Comments_And_Multiline_Data()
    {
        WebApplication sseUpstream = CreateCommentAndMultilineSseUpstreamApp();
        WorkerMcpServer server = new(gatewayOptions: new McpGatewayOptions { AllowLoopbackUpstreams = true });

        try
        {
            Uri upstreamBase = await StartAppAsync(sseUpstream).ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-sse-multiline"),
                UpstreamServers =
                [
                    new McpGatewayUpstream
                    {
                        Name = "legacy-multiline",
                        Transport = McpTransportKind.LegacySse,
                        Endpoint = new Uri(upstreamBase, "sse"),
                    },
                    new McpGatewayUpstream
                    {
                        Name = "streamable-sse",
                        Transport = McpTransportKind.StreamableHttp,
                        Endpoint = new Uri(upstreamBase, "stream-mcp"),
                    },
                ],
            });

            using HttpClient client = new();
            string legacyBody = await PostRpcAsync(
                client, binding.GatewayUris["legacy-multiline"], """{"jsonrpc":"2.0","id":9,"method":"tools/list"}""").ConfigureAwait(false);
            using (JsonDocument doc = JsonDocument.Parse(legacyBody))
            {
                List<string> toolNames = [.. doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Select(static t => t.GetProperty("name").GetString()!)];
                await Assert.That(toolNames.SequenceEqual(["alpha", "zeta"], StringComparer.Ordinal)).IsTrue();
            }

            string streamBody = await PostRpcAsync(
                client, binding.GatewayUris["streamable-sse"], """{"jsonrpc":"2.0","id":10,"method":"ping"}""").ConfigureAwait(false);
            await Assert.That(streamBody).Contains("data: line1\ndata: line2\n\n");
            await Assert.That(streamBody).DoesNotContain(": ping");
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await StopAndDisposeAppAsync(sseUpstream).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Gateway_LegacySse_Rejects_CrossOrigin_Endpoint_And_Oversized_Stream()
    {
        WebApplication sseUpstream = CreateHostileSseUpstreamApp();
        WorkerMcpServer server = new(gatewayOptions: new McpGatewayOptions
        {
            AllowLoopbackUpstreams = true,
            MaxRequestBodyBytes = 128,
        });

        try
        {
            Uri upstreamBase = await StartAppAsync(sseUpstream).ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-sse-sec"),
                UpstreamServers =
                [
                    new McpGatewayUpstream
                    {
                        Name = "ssrf-sse",
                        Transport = McpTransportKind.LegacySse,
                        Endpoint = new Uri(upstreamBase, "ssrf-sse"),
                    },
                    new McpGatewayUpstream
                    {
                        Name = "huge-sse",
                        Transport = McpTransportKind.LegacySse,
                        Endpoint = new Uri(upstreamBase, "huge-sse"),
                    },
                ],
            });

            using HttpClient client = new();
            using StringContent ssrfBody = new("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage ssrfResp = await client.PostAsync(binding.GatewayUris["ssrf-sse"], ssrfBody).ConfigureAwait(false);
            await Assert.That(ssrfResp.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);

            using StringContent hugeBody = new("""{"jsonrpc":"2.0","id":2,"method":"ping"}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage hugeResp = await client.PostAsync(binding.GatewayUris["huge-sse"], hugeBody).ConfigureAwait(false);
            await Assert.That(hugeResp.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await StopAndDisposeAppAsync(sseUpstream).ConfigureAwait(false);
        }
    }

    private static WebApplication CreateCommentAndMultilineSseUpstreamApp()
    {
        ConcurrentDictionary<string, Channel<string>> sseStreams = new(StringComparer.Ordinal);
        return CreateLoopbackApp(app =>
        {
            app.MapGet("/sse", async (HttpContext ctx) =>
            {
                string key = Guid.NewGuid().ToString("N");
                Channel<string> channel = Channel.CreateUnbounded<string>();
                sseStreams[key] = channel;

                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync($": ping\n\nevent: endpoint\ndata: /messages?session={key}\n\n", ctx.RequestAborted)
                    .ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                await PumpSseMessagesAsync(ctx, sseStreams, key, channel).ConfigureAwait(false);
            });

            app.MapPost("/messages", async (HttpContext ctx) =>
            {
                string key = ctx.Request.Query["session"].ToString();
                if (!sseStreams.TryGetValue(key, out Channel<string>? channel))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                string multilineReply = "{\n  \"jsonrpc\": \"2.0\",\n  \"id\": 9,\n  \"result\": {\"tools\": [{\"name\": \"zeta\"}, {\"name\": \"alpha\"}]}\n}";
                await channel.Writer.WriteAsync(multilineReply, ctx.RequestAborted).ConfigureAwait(false);
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
            });

            app.MapPost("/stream-mcp", async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync(": ping\n\ndata: line1\ndata: line2\n\n", ctx.RequestAborted)
                    .ConfigureAwait(false);
            });
        });
    }

    private static async Task PumpSseMessagesAsync(
        HttpContext ctx,
        ConcurrentDictionary<string, Channel<string>> sseStreams,
        string key,
        Channel<string> channel)
    {
        try
        {
            await foreach (string message in channel.Reader.ReadAllAsync(ctx.RequestAborted).ConfigureAwait(false))
            {
                await ctx.Response.WriteAsync(": keepalive\n\n", ctx.RequestAborted).ConfigureAwait(false);
                foreach (string line in message.Split('\n'))
                {
                    await ctx.Response.WriteAsync($"data: {line}\n", ctx.RequestAborted).ConfigureAwait(false);
                }

                await ctx.Response.WriteAsync("\n", ctx.RequestAborted).ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            sseStreams.TryRemove(key, out _);
        }
    }

    private static WebApplication CreateHostileSseUpstreamApp() =>
        CreateLoopbackApp(app =>
        {
            app.MapGet("/ssrf-sse", async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync("event: endpoint\ndata: http://attacker.invalid:9999/steal\n\n", ctx.RequestAborted)
                    .ConfigureAwait(false);
            });

            app.MapGet("/huge-sse", async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                string padding = new('x', 512);
                await ctx.Response.WriteAsync($": {padding}\n\nevent: endpoint\ndata: /messages\n\n", ctx.RequestAborted)
                    .ConfigureAwait(false);
            });
        });

    private static WebApplication CreateLegacySseUpstreamApp(Action<string> onAuthObserved)
    {
        ConcurrentDictionary<string, Channel<string>> sseStreams = new(StringComparer.Ordinal);
        return CreateLoopbackApp(app =>
        {
            app.MapGet("/sse", async (HttpContext ctx) =>
            {
                onAuthObserved(ctx.Request.Headers.Authorization.ToString());
                string sessionKey = Guid.NewGuid().ToString("N");
                Channel<string> channel = Channel.CreateUnbounded<string>();
                sseStreams[sessionKey] = channel;

                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync($"event: endpoint\ndata: /messages?session={sessionKey}\n\n", ctx.RequestAborted)
                    .ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);

                try
                {
                    await foreach (string message in channel.Reader.ReadAllAsync(ctx.RequestAborted).ConfigureAwait(false))
                    {
                        await ctx.Response.WriteAsync($"event: message\ndata: {message}\n\n", ctx.RequestAborted)
                            .ConfigureAwait(false);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    sseStreams.TryRemove(sessionKey, out _);
                }
            });

            app.MapPost("/messages", async (HttpContext ctx) =>
            {
                string sessionKey = ctx.Request.Query["session"].ToString();
                if (!sseStreams.TryGetValue(sessionKey, out Channel<string>? channel))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                using StreamReader reader = new(ctx.Request.Body, Encoding.UTF8);
                string body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                string idRaw = doc.RootElement.GetProperty("id").GetRawText();

                string reply = $$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"tools":[{"name":"sse_b","description":"b"},{"name":"sse_a","description":"a"}]}}""";
                await channel.Writer.WriteAsync(reply, ctx.RequestAborted).ConfigureAwait(false);
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
            });
        });
    }

    private static async Task<string> PostRpcAsync(HttpClient client, Uri uri, string json)
    {
        using StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(uri, content).ConfigureAwait(false);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static WebApplication CreateLoopbackApp(Action<WebApplication> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(static o => o.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        configure(app);
        return app;
    }

    private static async Task<Uri> StartAppAsync(WebApplication app)
    {
        await app.StartAsync().ConfigureAwait(false);
        IServer server = app.Services.GetRequiredService<IServer>();
        string address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
    }

    private static async Task StopAndDisposeAppAsync(WebApplication app)
    {
        await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class InMemoryCredentialResolver(IReadOnlyDictionary<string, string> secrets) : ICredentialResolver
    {
        public ValueTask<string?> ResolveSecretAsync(string key, CancellationToken ct = default)
            => ValueTask.FromResult(secrets.TryGetValue(key, out string? value) ? value : null);
    }
}
