// ChatGatewayBridgeSample.cs — Reference Pattern 2 template (copy into your host project).
//
// Required NuGet packages in your host .csproj:
//   - AgentSdk.Abstractions
//   - AgentSdk.Extensions.DependencyInjection
//   - AgentSdk.Mcp
//   - AgentSdk.Nats
//   - Microsoft.Extensions.DependencyInjection
//
// Security invariant:
//   - This gateway ships ZERO CLI binaries and spawns ZERO subprocesses
//     (RegisterLocalProcessHost = false, UseNatsAgentClient = true).
//   - External chat and ticket tokens are resolved strictly in-memory inside the gateway via
//     ICredentialResolver and are NEVER serialized into NATS work items, disk configs, or worker
//     subprocess environments.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Mcp;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Nats.Fabric;
using Microsoft.Extensions.DependencyInjection;

namespace AgentSdk.Templates.ChatGatewayMcpBridge;

/// <summary>
/// Configuration model matching <c>appsettings.example.json</c> (secret key names only).
/// </summary>
public sealed record GatewayBridgeSettings
{
    public string NatsUrl { get; init; } = "nats://nats-broker:4222";
    public string SubjectPrefix { get; init; } = "ag";
    public string Profile { get; init; } = "default";
    public int Replicas { get; init; } = 1;
    public int MaxRequestBodyBytes { get; init; } = McpGatewayOptions.DefaultMaxRequestBodyBytes;
    public bool AllowLoopbackUpstreams { get; init; }
    public string DefaultAgentSlug { get; init; } = "support-triage";
    public string WorkingDirectory { get; init; } = "/workspaces/app";

    // Logical secret key names resolved strictly in-memory by ICredentialResolver.
    public string ChatBotTokenKey { get; init; } = "chat/slack-bot-token";
    public string TicketApiTokenKey { get; init; } = "tickets/issue-tracker-token";

    public Uri ChatApiBaseUri { get; init; } = new("https://chat-api.example.com/", UriKind.Absolute);
    public Uri TicketApiBaseUri { get; init; } = new("https://tickets.example.com/", UriKind.Absolute);
    public Uri? OptionalTicketMcpUpstream { get; init; }
}

/// <summary>
/// Entrypoint demonstrating stateless gateway composition using <c>AddAgentSdk()</c>,
/// <c>AddAgentNats(...)</c> (<see cref="NatsAgentClient"/>), and <see cref="WorkerMcpServer"/>.
/// </summary>
public static class ChatGatewayBridgeSample
{
    public static async Task RunAsync(
        GatewayBridgeSettings settings,
        ICredentialResolver credentialResolver,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentialResolver);

        // Hardened HttpClient: redirects disabled, 5-minute pooled connection recycling,
        // and DNS-rebinding/IMDS/private-range SSRF checks on ConnectCallback.
        McpGatewayOptions gatewayOptions = new()
        {
            AllowLoopbackUpstreams = settings.AllowLoopbackUpstreams,
            MaxRequestBodyBytes = settings.MaxRequestBodyBytes,
        };
        using HttpClient outboundHttpClient = new(
            McpGateway.CreateSafeHttpHandler(gatewayOptions),
            disposeHandler: true);

        ServiceCollection services = new();

        // Register the host's secret vault resolver (backed by Key Vault, Vault, or HSM in prod).
        services.AddSingleton(credentialResolver);

        // Register core AgentSDK services without local CLI/subprocess hosting.
        services.AddAgentSdk(options =>
        {
            options.RegisterLocalProcessHost = false;
            options.IdleSleepTimeout = TimeSpan.FromMinutes(10);
        });

        // Register the distributed NATS fabric and replace IAgentClient with NatsAgentClient.
        services.AddAgentNats(options =>
        {
            options.Url = settings.NatsUrl;
            options.SubjectPrefix = settings.SubjectPrefix;
            options.Profile = settings.Profile;
            options.Storage = StreamStorage.File;
            options.Replicas = settings.Replicas;
            options.UseNatsAgentClient = true;
            // options.ConfigureConnection = opts => opts with { AuthOpts = ... };
        });

        // Explicitly configure WorkerMcpServer with hardened gateway options and the resolver.
        services.AddSingleton(sp => new WorkerMcpServer(
            credentialResolver: sp.GetRequiredService<ICredentialResolver>(),
            gatewayHttpClient: outboundHttpClient,
            timeProvider: sp.GetService<TimeProvider>(),
            gatewayOptions: gatewayOptions));

        await using ServiceProvider provider = services.BuildServiceProvider();

        // Start the stateless Streamable HTTP (2026-07-28) MCP server lazily on 127.0.0.1:0.
        // In production, place an mTLS/private-ingress reverse proxy in front of the scoped route
        // so remote workers can call back using only the ephemeral 256-bit capability token.
        WorkerMcpServer mcpServer = provider.GetRequiredService<WorkerMcpServer>();
        await mcpServer.StartAsync(ct).ConfigureAwait(false);

        // Register the 3 scoped bridge tools. Only logical secret key names are wired here.
        ICustomMcpTool[] bridgeTools =
        [
            new ChannelRespondTool(credentialResolver, outboundHttpClient, settings.ChatApiBaseUri, settings.ChatBotTokenKey),
            new ChannelReactTool(credentialResolver, outboundHttpClient, settings.ChatApiBaseUri, settings.ChatBotTokenKey),
            new TicketCommentTool(credentialResolver, outboundHttpClient, settings.TicketApiBaseUri, settings.TicketApiTokenKey),
        ];

        SessionId sessionId = new($"chat-{Guid.NewGuid():N}");
        RunId runId = new($"run-{Guid.NewGuid():N}");

        // Optional: also proxy an upstream external MCP server with in-memory secret injection
        // and explicit tool filtering.
        IReadOnlyList<McpGatewayUpstream> upstreams = settings.OptionalTicketMcpUpstream is null
            ? []
            :
            [
                new McpGatewayUpstream
                {
                    Name = "tickets",
                    Endpoint = settings.OptionalTicketMcpUpstream,
                    CredentialHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = settings.TicketApiTokenKey,
                    },
                    ToolFilter = new McpGatewayFilter
                    {
                        AllowTools = new HashSet<string>(StringComparer.Ordinal)
                        {
                            "get_ticket",
                            "list_comments",
                        },
                    },
                },
            ];

        SessionCapabilityRegistration registration = new()
        {
            SessionId = sessionId,
            RunId = runId,
            AgentSlug = settings.DefaultAgentSlug,
            GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal)
            {
                WorkerMcpServer.CustomPack,
            },
            CustomTools = bridgeTools,
            UpstreamServers = upstreams,
        };

        SessionMcpBinding binding = mcpServer.RegisterSession(registration);
        try
        {
            // IAgentClient resolves to NatsAgentClient when UseNatsAgentClient = true.
            IAgentClient agentClient = provider.GetRequiredService<IAgentClient>();
            IReadOnlyList<WorkerNodeInfo> workers = await agentClient.ListWorkersAsync(ct).ConfigureAwait(false);
            Console.WriteLine($"Gateway ready; active workers={workers.Count}; mcpRoute=/mcp/<redacted-token>");

            // Dispatch the user turn to a remote AgentSdk.Worker node over NATS.
            // No chat/ticket bot tokens are included in AgentSessionOptions or PromptInput.
            // Hand binding.WorkerMcpUri and binding.GatewayUris strictly to the worker's scoped
            // MCP transport configuration over mTLS / private ingress — never put the capability
            // token inside prompt text, logs, or NATS payloads.
            AgentRunResult result = await agentClient.RunAsync(
                new AgentRunRequest
                {
                    Session = new AgentSessionOptions
                    {
                        SessionId = sessionId,
                        RunId = runId,
                        Agent = settings.DefaultAgentSlug,
                        WorkingDirectory = settings.WorkingDirectory,
                    },
                    Prompt = PromptInput.FromText(
                        "Triage ticket TICKET-1042 and reply in channel C-OPS using the scoped MCP tools (channel_respond, channel_react, ticket_comment)."),
                    CloseAfterRun = true,
                },
                ct).ConfigureAwait(false);

            Console.WriteLine($"Run completed with status={result.FinalSnapshot.State}");
        }
        finally
        {
            // Immediately invalidate the 256-bit capability token so subsequent calls return 401.
            mcpServer.RevokeSession(binding.Token);
        }
    }
}

/// <summary>
/// Posts a message to a chat channel using a bot token resolved strictly in-memory inside the gateway.
/// </summary>
public sealed class ChannelRespondTool(
    ICredentialResolver credentialResolver,
    HttpClient httpClient,
    Uri chatApiBaseUri,
    string botTokenSecretKey) : ICustomMcpTool
{
    public string Name => "channel_respond";

    public string Description => "Posts a reply message to an authorized chat channel or thread.";

    public string InputSchemaJson =>
        """{"additionalProperties":false,"properties":{"channelId":{"type":"string"},"text":{"type":"string"},"threadId":{"type":"string"}},"required":["channelId","text"],"type":"object"}""";

    public async Task<McpToolCallResult> ExecuteAsync(
        SessionId sessionId,
        string argumentsJson,
        CancellationToken ct = default)
    {
        if (!TryParseArgs(argumentsJson, out string? channelId, out string? text, out string? threadId, out string? error))
        {
            return McpToolCallResult.Text(error!, isError: true);
        }

        string? token = await credentialResolver.ResolveSecretAsync(botTokenSecretKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return McpToolCallResult.Text($"Credential key '{botTokenSecretKey}' is unavailable.", isError: true);
        }

        Uri endpoint = new(chatApiBaseUri, "api/messages");
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-AgentSdk-Session", sessionId.Value);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { channelId, text, threadId }),
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return McpToolCallResult.Text($"channel_respond failed with HTTP {(int)response.StatusCode}.", isError: true);
        }

        return McpToolCallResult.Text($"Message posted to channel '{channelId}'.");
    }

    private static bool TryParseArgs(
        string json,
        out string? channelId,
        out string? text,
        out string? threadId,
        out string? error)
    {
        channelId = null;
        text = null;
        threadId = null;
        error = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Arguments must be a JSON object.";
                return false;
            }

            channelId = root.TryGetProperty("channelId", out JsonElement c) ? c.GetString() : null;
            text = root.TryGetProperty("text", out JsonElement t) ? t.GetString() : null;
            threadId = root.TryGetProperty("threadId", out JsonElement th) ? th.GetString() : null;

            if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(text))
            {
                error = "Both 'channelId' and 'text' are required non-empty strings.";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON arguments: {ex.Message}";
            return false;
        }
    }
}

/// <summary>
/// Adds an emoji reaction to a chat message using a bot token resolved strictly in-memory inside the gateway.
/// </summary>
public sealed class ChannelReactTool(
    ICredentialResolver credentialResolver,
    HttpClient httpClient,
    Uri chatApiBaseUri,
    string botTokenSecretKey) : ICustomMcpTool
{
    public string Name => "channel_react";

    public string Description => "Adds an emoji reaction to an existing chat message.";

    public string InputSchemaJson =>
        """{"additionalProperties":false,"properties":{"channelId":{"type":"string"},"emoji":{"type":"string"},"messageId":{"type":"string"}},"required":["channelId","messageId","emoji"],"type":"object"}""";

    public async Task<McpToolCallResult> ExecuteAsync(
        SessionId sessionId,
        string argumentsJson,
        CancellationToken ct = default)
    {
        if (!TryParseArgs(argumentsJson, out string? channelId, out string? messageId, out string? emoji, out string? error))
        {
            return McpToolCallResult.Text(error!, isError: true);
        }

        string? token = await credentialResolver.ResolveSecretAsync(botTokenSecretKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return McpToolCallResult.Text($"Credential key '{botTokenSecretKey}' is unavailable.", isError: true);
        }

        Uri endpoint = new(chatApiBaseUri, "api/reactions");
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-AgentSdk-Session", sessionId.Value);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { channelId, messageId, emoji }),
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return McpToolCallResult.Text($"channel_react failed with HTTP {(int)response.StatusCode}.", isError: true);
        }

        return McpToolCallResult.Text($"Reaction '{emoji}' added to message '{messageId}'.");
    }

    private static bool TryParseArgs(
        string json,
        out string? channelId,
        out string? messageId,
        out string? emoji,
        out string? error)
    {
        channelId = null;
        messageId = null;
        emoji = null;
        error = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Arguments must be a JSON object.";
                return false;
            }

            channelId = root.TryGetProperty("channelId", out JsonElement c) ? c.GetString() : null;
            messageId = root.TryGetProperty("messageId", out JsonElement m) ? m.GetString() : null;
            emoji = root.TryGetProperty("emoji", out JsonElement e) ? e.GetString() : null;

            if (string.IsNullOrWhiteSpace(channelId) ||
                string.IsNullOrWhiteSpace(messageId) ||
                string.IsNullOrWhiteSpace(emoji))
            {
                error = "'channelId', 'messageId', and 'emoji' are required non-empty strings.";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON arguments: {ex.Message}";
            return false;
        }
    }
}

/// <summary>
/// Appends a comment to an external issue or ticket using an API token resolved strictly in-memory inside the gateway.
/// </summary>
public sealed class TicketCommentTool(
    ICredentialResolver credentialResolver,
    HttpClient httpClient,
    Uri ticketApiBaseUri,
    string ticketTokenSecretKey) : ICustomMcpTool
{
    public string Name => "ticket_comment";

    public string Description => "Posts a comment to an external issue or support ticket.";

    public string InputSchemaJson =>
        """{"additionalProperties":false,"properties":{"body":{"type":"string"},"internalOnly":{"default":false,"type":"boolean"},"ticketId":{"type":"string"}},"required":["ticketId","body"],"type":"object"}""";

    public async Task<McpToolCallResult> ExecuteAsync(
        SessionId sessionId,
        string argumentsJson,
        CancellationToken ct = default)
    {
        if (!TryParseArgs(argumentsJson, out string? ticketId, out string? body, out bool internalOnly, out string? error))
        {
            return McpToolCallResult.Text(error!, isError: true);
        }

        string? token = await credentialResolver.ResolveSecretAsync(ticketTokenSecretKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return McpToolCallResult.Text($"Credential key '{ticketTokenSecretKey}' is unavailable.", isError: true);
        }

        Uri endpoint = new(ticketApiBaseUri, $"api/tickets/{Uri.EscapeDataString(ticketId!)}/comments");
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-AgentSdk-Session", sessionId.Value);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { body, internalOnly }),
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return McpToolCallResult.Text($"ticket_comment failed with HTTP {(int)response.StatusCode}.", isError: true);
        }

        return McpToolCallResult.Text($"Comment added to ticket '{ticketId}'.");
    }

    private static bool TryParseArgs(
        string json,
        out string? ticketId,
        out string? body,
        out bool internalOnly,
        out string? error)
    {
        ticketId = null;
        body = null;
        internalOnly = false;
        error = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Arguments must be a JSON object.";
                return false;
            }

            ticketId = root.TryGetProperty("ticketId", out JsonElement id) ? id.GetString() : null;
            body = root.TryGetProperty("body", out JsonElement b) ? b.GetString() : null;
            if (root.TryGetProperty("internalOnly", out JsonElement flag) &&
                flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                internalOnly = flag.GetBoolean();
            }

            if (string.IsNullOrWhiteSpace(ticketId) || string.IsNullOrWhiteSpace(body))
            {
                error = "Both 'ticketId' and 'body' are required non-empty strings.";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON arguments: {ex.Message}";
            return false;
        }
    }
}
