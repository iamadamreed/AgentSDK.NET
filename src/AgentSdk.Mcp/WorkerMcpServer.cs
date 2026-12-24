using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentSdk.Mcp;

/// <summary>
/// Embedded loopback stateless Streamable HTTP MCP server (<c>2026-07-28</c>) hosting scoped
/// cross-model collaboration tool packs and the upstream <see cref="McpGateway"/> proxy.
/// </summary>
/// <remarks>
/// <para>
/// <b>Stateless Streamable HTTP (<c>2026-07-28</c>):</b> no server-side HTTP session state is kept.
/// Every request authenticates strictly via its per-session 256-bit base64url route token
/// (<c>/mcp/{token}</c> or <c>/mcp-gateway/{token}/{serverName}</c>). <c>DELETE</c> returns
/// <c>204 No Content</c> and <c>GET</c> returns <c>405 Method Not Allowed</c> because unsolicited
/// server-initiated SSE streams are not used.
/// </para>
/// <para>
/// <b>Fast minimal host startup:</b> uses <see cref="WebApplication.CreateEmptyBuilder(WebApplicationOptions)"/> with only
/// <c>AddRoutingCore</c> and <c>UseKestrelCore</c>, avoiding the slow slim-builder and full-host
/// middleware/configuration overhead on macOS <c>net10.0</c>.
/// </para>
/// <para>
/// <b>Connection pooling:</b> the default gateway <see cref="HttpClient"/> configures
/// <see cref="SocketsHttpHandler.PooledConnectionLifetime"/> to 5 minutes so pooled upstream
/// connections periodically recycle to observe DNS changes without sacrificing keep-alive reuse.
/// </para>
/// </remarks>
public sealed class WorkerMcpServer : IAsyncDisposable
{
    /// <summary>Tool pack name for governed messaging tools.</summary>
    public const string CollaborationPack = "collaboration";

    /// <summary>Tool pack name for fabric subagent orchestration tools.</summary>
    public const string SubagentsPack = "subagents";

    /// <summary>Tool pack name for human-in-the-loop gate tools.</summary>
    public const string HumanGatesPack = "human_gates";

    /// <summary>Tool pack name for guarded statechart decision tools.</summary>
    public const string StatechartPack = "statechart";

    /// <summary>Tool pack name for shared run artifact tools.</summary>
    public const string ArtifactsPack = "artifacts";

    /// <summary>Tool pack name for host-application custom tools.</summary>
    public const string CustomPack = "custom";

    /// <summary>MCP protocol version implemented by this server.</summary>
    public const string ProtocolVersion = "2026-07-28";

    /// <summary>Prefix emitted by yield-and-hibernate tool results.</summary>
    public const string YieldWaitPrefix = "__YIELD_WAIT__:";

    private const string YieldWaitSuffix = "End turn cleanly now.";

    private const string EmptyObjectSchema = """{"additionalProperties":false,"properties":{},"type":"object"}""";

    private const string SendMessageSchema =
        """{"additionalProperties":false,"properties":{"content":{"type":"string"},"to":{"type":"string"},"urgent":{"default":false,"type":"boolean"}},"required":["to","content"],"type":"object"}""";

    private const string SpawnSubagentSchema =
        """{"additionalProperties":false,"properties":{"agent":{"type":"string"},"artifactRefs":{"items":{"type":"string"},"type":"array"},"branch":{"type":"string"},"brief":{"type":"string"}},"required":["agent","brief"],"type":"object"}""";

    private const string ForkSubagentSchema =
        """{"additionalProperties":false,"properties":{"branchName":{"type":"string"},"taskPrompt":{"type":"string"}},"required":["branchName","taskPrompt"],"type":"object"}""";

    private const string SpawnParallelSchema =
        """{"additionalProperties":false,"properties":{"joinPolicy":{"enum":["all","quorum"],"type":"string"},"quorum":{"type":"integer"},"tasks":{"items":{"additionalProperties":false,"properties":{"agent":{"type":"string"},"artifactRefs":{"items":{"type":"string"},"type":"array"},"brief":{"type":"string"},"fork":{"default":false,"type":"boolean"}},"required":["agent","brief"],"type":"object"},"type":"array"}},"required":["tasks","joinPolicy"],"type":"object"}""";

    private const string AwaitSubagentsSchema =
        """{"additionalProperties":false,"properties":{"childIds":{"items":{"type":"string"},"type":"array"}},"required":["childIds"],"type":"object"}""";

    private const string AskHumanSchema =
        """{"additionalProperties":false,"properties":{"allowFreeText":{"default":true,"type":"boolean"},"options":{"items":{"additionalProperties":false,"properties":{"description":{"type":"string"},"id":{"type":"string"},"label":{"type":"string"}},"required":["id","label"],"type":"object"},"type":"array"},"question":{"type":"string"}},"required":["question"],"type":"object"}""";

    private const string SubmitPlanSchema =
        """{"additionalProperties":false,"properties":{"planMarkdown":{"type":"string"},"taskDagJson":{"type":"string"},"title":{"type":"string"}},"required":["title","planMarkdown"],"type":"object"}""";

    private const string RequestApprovalSchema =
        """{"additionalProperties":false,"properties":{"action":{"type":"string"},"detailsJson":{"type":"string"}},"required":["action","detailsJson"],"type":"object"}""";

    private const string ChooseTransitionSchema =
        """{"additionalProperties":false,"properties":{"payloadJson":{"type":"string"},"transitionEvent":{"type":"string"}},"required":["transitionEvent"],"type":"object"}""";

    private const string WriteArtifactSchema =
        """{"additionalProperties":false,"properties":{"content":{"type":"string"},"contentType":{"type":"string"},"name":{"type":"string"}},"required":["name","contentType","content"],"type":"object"}""";

    private const string ReadArtifactSchema =
        """{"additionalProperties":false,"properties":{"name":{"type":"string"}},"required":["name"],"type":"object"}""";

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly ConcurrentDictionary<string, RegisteredSession> _sessions = new(StringComparer.Ordinal);
    private readonly IArtifactStore? _artifactStore;
    private readonly ICollaborationBusHandler? _collaborationHandler;
    private readonly ISubagentBusHandler? _subagentHandler;
    private readonly IHumanGateBusHandler? _humanGateHandler;
    private readonly IStatechartDecisionHandler? _statechartHandler;
    private readonly HttpClient _gatewayHttpClient;
    private readonly bool _ownsHttpClient;
    private readonly McpGateway _gateway;
    private readonly McpGatewayOptions _gatewayOptions;
    private readonly TimeProvider _timeProvider;

    private WebApplication? _app;
    private Uri? _baseUri;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="WorkerMcpServer"/> with optional server-level handlers and gateway dependencies.
    /// </summary>
    /// <param name="artifactStore">Optional server-level artifact store.</param>
    /// <param name="collaborationHandler">Optional server-level collaboration bus handler.</param>
    /// <param name="subagentHandler">Optional server-level subagent bus handler.</param>
    /// <param name="humanGateHandler">Optional server-level human gate bus handler.</param>
    /// <param name="statechartHandler">Optional server-level statechart decision handler.</param>
    /// <param name="credentialResolver">Optional credential resolver for gateway secret header injection.</param>
    /// <param name="gatewayHttpClient">Optional HTTP client for upstream gateway requests (caller-owned).</param>
    /// <param name="timeProvider">Optional time provider.</param>
    /// <param name="gatewayOptions">Optional security and request/response size limit options for the embedded gateway and server.</param>
    public WorkerMcpServer(
        IArtifactStore? artifactStore = null,
        ICollaborationBusHandler? collaborationHandler = null,
        ISubagentBusHandler? subagentHandler = null,
        IHumanGateBusHandler? humanGateHandler = null,
        IStatechartDecisionHandler? statechartHandler = null,
        ICredentialResolver? credentialResolver = null,
        HttpClient? gatewayHttpClient = null,
        TimeProvider? timeProvider = null,
        McpGatewayOptions? gatewayOptions = null)
    {
        McpGatewayOptions resolvedOptions = gatewayOptions ?? new McpGatewayOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resolvedOptions.MaxRequestBodyBytes, nameof(gatewayOptions));

        _gatewayOptions = resolvedOptions;
        _artifactStore = artifactStore;
        _collaborationHandler = collaborationHandler;
        _subagentHandler = subagentHandler;
        _humanGateHandler = humanGateHandler;
        _statechartHandler = statechartHandler;
        _ownsHttpClient = gatewayHttpClient is null;
        _gatewayHttpClient = gatewayHttpClient ?? new HttpClient(
            McpGateway.CreateSafeHttpHandler(resolvedOptions),
            disposeHandler: true);
        _gateway = new McpGateway(_gatewayHttpClient, credentialResolver, resolvedOptions);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets the bound loopback base URI once started; otherwise <see langword="null"/>.
    /// </summary>
    public Uri? BaseUri => _baseUri;

    /// <summary>
    /// Gets the embedded <see cref="McpGateway"/> used by gateway routes.
    /// </summary>
    public McpGateway Gateway => _gateway;

    /// <summary>
    /// Starts the embedded loopback HTTP listener lazily and idempotently on <c>127.0.0.1:0</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_baseUri is not null)
        {
            return;
        }

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_baseUri is not null)
            {
                return;
            }

            // Empty builder avoids slow slim-builder/full-host startup overhead on macOS net10.0.
            WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.Services.AddRoutingCore();
            builder.WebHost.UseKestrelCore();
            builder.WebHost.ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, 0));

            WebApplication app = builder.Build();
            app.MapPost("/mcp/{token}", new RequestDelegate(HandleMcpPostAsync));
            app.MapMethods("/mcp/{token}", ["GET", "DELETE"], new RequestDelegate(HandleMcpNonPostAsync));
            app.MapMethods("/mcp-gateway/{token}/{serverName}", ["GET", "POST", "DELETE"], new RequestDelegate(HandleGatewayAsync));

            await app.StartAsync(ct).ConfigureAwait(false);

            IServer server = app.Services.GetRequiredService<IServer>();
            IServerAddressesFeature? addresses = server.Features.Get<IServerAddressesFeature>();
            string? bound = addresses?.Addresses.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(bound))
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Failed to determine bound loopback address for WorkerMcpServer.");
            }

            _app = app;
            _baseUri = new Uri(bound.TrimEnd('/') + "/", UriKind.Absolute);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// Registers a session's capabilities and issues a unique 256-bit base64url loopback binding.
    /// </summary>
    /// <param name="registration">Session capability registration.</param>
    /// <returns>Issued capability token and loopback endpoint URIs.</returns>
    public SessionMcpBinding RegisterSession(SessionCapabilityRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        Uri baseUri = _baseUri
            ?? throw new InvalidOperationException("WorkerMcpServer must be started via StartAsync before registering sessions.");

        HashSet<string> packs = new(registration.GrantedToolPacks, StringComparer.Ordinal);
        Dictionary<string, ICustomMcpTool> customTools = new(StringComparer.Ordinal);
        foreach (ICustomMcpTool tool in registration.CustomTools)
        {
            customTools[tool.Name] = tool;
        }

        Dictionary<string, McpGatewayUpstream> upstreams = new(StringComparer.Ordinal);
        Dictionary<string, Uri> gatewayUris = new(StringComparer.Ordinal);
        string token = GenerateToken();

        foreach (McpGatewayUpstream upstream in registration.UpstreamServers)
        {
            upstreams[upstream.Name] = upstream;
            gatewayUris[upstream.Name] = new Uri(
                baseUri,
                $"mcp-gateway/{token}/{Uri.EscapeDataString(upstream.Name)}");
        }

        RegisteredSession registered = new(registration, packs, customTools, upstreams);
        _sessions[token] = registered;

        Uri workerUri = new(baseUri, $"mcp/{token}");
        return new SessionMcpBinding(token, registration.SessionId, workerUri, gatewayUris);
    }

    /// <summary>
    /// Revokes a session capability token so subsequent requests immediately receive <c>401 Unauthorized</c>.
    /// </summary>
    /// <param name="token">Capability token to revoke.</param>
    /// <returns><see langword="true"/> if the token existed and was revoked; otherwise <see langword="false"/>.</returns>
    public bool RevokeSession(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        return _sessions.TryRemove(token, out _);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _sessions.Clear();

        WebApplication? app = Interlocked.Exchange(ref _app, null);
        if (app is not null)
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }

        if (_ownsHttpClient)
        {
            _gatewayHttpClient.Dispose();
        }

        _startGate.Dispose();
    }

    private Task HandleMcpNonPostAsync(HttpContext context)
    {
        if (!TryAuthenticate(context, out _))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        // Stateless 2026-07-28 transport: no server-side SSE GET stream or session state to delete.
        if (HttpMethods.IsDelete(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }

        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.Headers.Allow = "POST, DELETE";
        return Task.CompletedTask;
    }

    private async Task HandleGatewayAsync(HttpContext context)
    {
        if (!TryAuthenticate(context, out RegisteredSession? session))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        string? rawName = context.Request.RouteValues["serverName"] as string;
        string serverName = string.IsNullOrEmpty(rawName) ? string.Empty : Uri.UnescapeDataString(rawName);
        if (!session.Upstreams.TryGetValue(serverName, out McpGatewayUpstream? upstream))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await _gateway.HandleAsync(context, upstream, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleMcpPostAsync(HttpContext context)
    {
        if (!TryAuthenticate(context, out RegisteredSession? session))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        byte[]? requestBytes = await TryReadBoundedMcpRequestAsync(context).ConfigureAwait(false);
        if (requestBytes is null)
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(requestBytes);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, null, -32700, "Parse error.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("method", out JsonElement methodProp) ||
                methodProp.ValueKind != JsonValueKind.String ||
                methodProp.GetString() is not { Length: > 0 } method)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonRpcErrorAsync(context.Response, null, -32600, "Invalid Request.", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            string? idRawJson = document.RootElement.TryGetProperty("id", out JsonElement idProp)
                ? idProp.GetRawText()
                : null;

            JsonElement? paramsElement = document.RootElement.TryGetProperty("params", out JsonElement p)
                ? p
                : null;

            await DispatchRpcAsync(context, session, method, idRawJson, paramsElement, context.RequestAborted)
                .ConfigureAwait(false);
        }
    }

    private async Task DispatchRpcAsync(
        HttpContext context,
        RegisteredSession session,
        string method,
        string? idRawJson,
        JsonElement? paramsElement,
        CancellationToken ct)
    {
        context.Response.Headers["MCP-Protocol-Version"] = ProtocolVersion;

        if (string.Equals(method, "notifications/initialized", StringComparison.Ordinal) ||
            (idRawJson is null && method.StartsWith("notifications/", StringComparison.Ordinal)))
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        if (idRawJson is null)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        if (string.Equals(method, "initialize", StringComparison.Ordinal))
        {
            await WriteInitializeResultAsync(context.Response, idRawJson, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "ping", StringComparison.Ordinal))
        {
            await WriteJsonRpcResultRawAsync(context.Response, idRawJson, "{}", ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "tools/list", StringComparison.Ordinal))
        {
            await WriteToolsListResultAsync(context.Response, idRawJson, session, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "tools/call", StringComparison.Ordinal))
        {
            await HandleToolCallAsync(context.Response, idRawJson, session, paramsElement, ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonRpcErrorAsync(context.Response, idRawJson, -32601, $"Method '{method}' not found.", ct)
            .ConfigureAwait(false);
    }

    private async Task HandleToolCallAsync(
        HttpResponse response,
        string idRawJson,
        RegisteredSession session,
        JsonElement? paramsElement,
        CancellationToken ct)
    {
        if (paramsElement is not { ValueKind: JsonValueKind.Object } parameters ||
            !parameters.TryGetProperty("name", out JsonElement nameProp) ||
            nameProp.ValueKind != JsonValueKind.String ||
            nameProp.GetString() is not { Length: > 0 } toolName)
        {
            await WriteJsonRpcErrorAsync(response, idRawJson, -32602, "Missing required 'name' parameter.", ct)
                .ConfigureAwait(false);
            return;
        }

        JsonElement arguments = parameters.TryGetProperty("arguments", out JsonElement argsProp) &&
                                argsProp.ValueKind == JsonValueKind.Object
            ? argsProp
            : default;

        McpToolCallResult? result = await ExecuteAuthorizedToolAsync(session, toolName, arguments, ct)
            .ConfigureAwait(false);

        if (result is null)
        {
            await WriteJsonRpcErrorAsync(
                response,
                idRawJson,
                -32601,
                $"Tool '{toolName}' is not available for this session.",
                ct).ConfigureAwait(false);
            return;
        }

        await WriteToolCallResultAsync(response, idRawJson, result, ct).ConfigureAwait(false);
    }

    private async Task<McpToolCallResult?> ExecuteAuthorizedToolAsync(
        RegisteredSession session,
        string toolName,
        JsonElement arguments,
        CancellationToken ct)
    {
        try
        {
            return toolName switch
            {
                "send_message" when session.Packs.Contains(CollaborationPack) =>
                    await ExecuteSendMessageAsync(session, arguments, ct).ConfigureAwait(false),
                "read_inbox" when session.Packs.Contains(CollaborationPack) =>
                    await ExecuteReadInboxAsync(session, ct).ConfigureAwait(false),
                "spawn_subagent" when session.Packs.Contains(SubagentsPack) =>
                    await ExecuteSpawnSubagentAsync(session, arguments, ct).ConfigureAwait(false),
                "fork_subagent" when session.Packs.Contains(SubagentsPack) =>
                    await ExecuteForkSubagentAsync(session, arguments, ct).ConfigureAwait(false),
                "spawn_parallel" when session.Packs.Contains(SubagentsPack) =>
                    await ExecuteSpawnParallelAsync(session, arguments, ct).ConfigureAwait(false),
                "await_subagents" when session.Packs.Contains(SubagentsPack) =>
                    await ExecuteAwaitSubagentsAsync(session, arguments, ct).ConfigureAwait(false),
                "ask_human" when session.Packs.Contains(HumanGatesPack) =>
                    await ExecuteAskHumanAsync(session, arguments, ct).ConfigureAwait(false),
                "submit_plan" when session.Packs.Contains(HumanGatesPack) =>
                    await ExecuteSubmitPlanAsync(session, arguments, ct).ConfigureAwait(false),
                "request_approval" when session.Packs.Contains(HumanGatesPack) =>
                    await ExecuteRequestApprovalAsync(session, arguments, ct).ConfigureAwait(false),
                "choose_transition" when session.Packs.Contains(StatechartPack) =>
                    await ExecuteChooseTransitionAsync(session, arguments, ct).ConfigureAwait(false),
                "write_artifact" when session.Packs.Contains(ArtifactsPack) =>
                    await ExecuteWriteArtifactAsync(session, arguments, ct).ConfigureAwait(false),
                "read_artifact" when session.Packs.Contains(ArtifactsPack) =>
                    await ExecuteReadArtifactAsync(session, arguments, ct).ConfigureAwait(false),
                "list_artifacts" when session.Packs.Contains(ArtifactsPack) =>
                    await ExecuteListArtifactsAsync(session, ct).ConfigureAwait(false),
                _ when session.Packs.Contains(CustomPack) &&
                       session.CustomTools.TryGetValue(toolName, out ICustomMcpTool? customTool) =>
                    await ExecuteCustomToolAsync(session, customTool, arguments, ct).ConfigureAwait(false),
                _ => null,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or TimeoutException or IOException)
        {
            return McpToolCallResult.Text(SecretRedactor.Redact(ex.Message), isError: true);
        }
    }

    private async Task<McpToolCallResult> ExecuteSendMessageAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        ICollaborationBusHandler? handler = session.Registration.CollaborationHandler ?? _collaborationHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Collaboration bus handler is not configured.", isError: true);
        }

        string to = GetRequiredString(arguments, "to");
        string content = GetRequiredString(arguments, "content");
        bool urgent = GetOptionalBoolean(arguments, "urgent", defaultValue: false);

        CollaborationMessageResult result = await handler
            .SendMessageAsync(session.Registration.SessionId, to, content, urgent, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.CollaborationMessageResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private async Task<McpToolCallResult> ExecuteReadInboxAsync(
        RegisteredSession session,
        CancellationToken ct)
    {
        ICollaborationBusHandler? handler = session.Registration.CollaborationHandler ?? _collaborationHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Collaboration bus handler is not configured.", isError: true);
        }

        IReadOnlyList<InboxMessageItem> messages = await handler
            .ReadInboxAsync(session.Registration.SessionId, ct)
            .ConfigureAwait(false);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("messages");
            JsonSerializer.Serialize(writer, messages, McpJsonContext.Default.IReadOnlyListInboxMessageItem);
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(DeterministicSchemaWriter.CanonicalizeUtf8(buffer.WrittenSpan)));
    }

    private async Task<McpToolCallResult> ExecuteSpawnSubagentAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = session.Registration.SubagentHandler ?? _subagentHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        SpawnSubagentRequest request = new(
            Agent: GetRequiredString(arguments, "agent"),
            Brief: GetRequiredString(arguments, "brief"),
            ArtifactRefs: GetOptionalStringArray(arguments, "artifactRefs"),
            Branch: GetOptionalString(arguments, "branch"));

        SpawnSubagentResult result = await handler
            .SpawnSubagentAsync(session.Registration.SessionId, request, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.SpawnSubagentResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private async Task<McpToolCallResult> ExecuteForkSubagentAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = session.Registration.SubagentHandler ?? _subagentHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        string branchName = GetRequiredString(arguments, "branchName");
        string taskPrompt = GetRequiredString(arguments, "taskPrompt");

        ForkSubagentResult result = await handler
            .ForkSubagentAsync(session.Registration.SessionId, branchName, taskPrompt, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.ForkSubagentResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private async Task<McpToolCallResult> ExecuteSpawnParallelAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = session.Registration.SubagentHandler ?? _subagentHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("tasks", out JsonElement tasksElement) ||
            tasksElement.ValueKind != JsonValueKind.Array)
        {
            return McpToolCallResult.Text("Missing required 'tasks' array parameter.", isError: true);
        }

        List<ParallelTaskSpec> tasks = [];
        foreach (JsonElement item in tasksElement.EnumerateArray())
        {
            tasks.Add(new ParallelTaskSpec(
                Agent: GetRequiredString(item, "agent"),
                Brief: GetRequiredString(item, "brief"),
                ArtifactRefs: GetOptionalStringArray(item, "artifactRefs"),
                Fork: GetOptionalBoolean(item, "fork", defaultValue: false)));
        }

        string joinPolicy = GetRequiredString(arguments, "joinPolicy");
        int? quorum = GetOptionalInt32(arguments, "quorum");

        ParallelSpawnResult result = await handler
            .SpawnParallelAsync(session.Registration.SessionId, tasks, joinPolicy, quorum, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.ParallelSpawnResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private async Task<McpToolCallResult> ExecuteAwaitSubagentsAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = session.Registration.SubagentHandler ?? _subagentHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        IReadOnlyList<string> childIds = GetOptionalStringArray(arguments, "childIds") ?? [];
        string message = await handler
            .AwaitSubagentsAsync(session.Registration.SessionId, childIds, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(message, "Pending child subagents."));
    }

    private async Task<McpToolCallResult> ExecuteAskHumanAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        IHumanGateBusHandler? handler = session.Registration.HumanGateHandler ?? _humanGateHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Human gate bus handler is not configured.", isError: true);
        }

        string question = GetRequiredString(arguments, "question");
        IReadOnlyList<HumanQuestionOption>? options = ParseQuestionOptions(arguments);
        bool allowFreeText = GetOptionalBoolean(arguments, "allowFreeText", defaultValue: true);

        HumanGateYieldResult result = await handler
            .AskHumanAsync(session.Registration.SessionId, question, options, allowFreeText, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending human reply ({result.InteractionId})."));
    }

    private async Task<McpToolCallResult> ExecuteSubmitPlanAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        IHumanGateBusHandler? handler = session.Registration.HumanGateHandler ?? _humanGateHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Human gate bus handler is not configured.", isError: true);
        }

        string title = GetRequiredString(arguments, "title");
        string planMarkdown = GetRequiredString(arguments, "planMarkdown");
        string? taskDagJson = GetOptionalString(arguments, "taskDagJson");

        IArtifactStore? artifactStore = session.Registration.ArtifactStore ?? _artifactStore;
        if (artifactStore is not null)
        {
            string scope = GetArtifactScope(session);
            string createdBy = session.Registration.AgentSlug ?? session.Registration.SessionId.Value;

            await artifactStore
                .WriteAsync(scope, "PLAN.md", "text/markdown", planMarkdown, createdBy, ct)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(taskDagJson))
            {
                await artifactStore
                    .WriteAsync(scope, "TASK_DAG.json", "application/json", taskDagJson, createdBy, ct)
                    .ConfigureAwait(false);
            }
        }

        HumanGateYieldResult result = await handler
            .SubmitPlanAsync(session.Registration.SessionId, title, planMarkdown, taskDagJson, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending plan approval ({result.InteractionId})."));
    }

    private async Task<McpToolCallResult> ExecuteRequestApprovalAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        IHumanGateBusHandler? handler = session.Registration.HumanGateHandler ?? _humanGateHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Human gate bus handler is not configured.", isError: true);
        }

        string action = GetRequiredString(arguments, "action");
        string detailsJson = GetRequiredString(arguments, "detailsJson");

        HumanGateYieldResult result = await handler
            .RequestApprovalAsync(session.Registration.SessionId, action, detailsJson, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending approval ({result.InteractionId})."));
    }

    private async Task<McpToolCallResult> ExecuteChooseTransitionAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        IStatechartDecisionHandler? handler = session.Registration.StatechartHandler ?? _statechartHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Statechart decision handler is not configured.", isError: true);
        }

        string transitionEvent = GetRequiredString(arguments, "transitionEvent");
        string? payloadJson = GetOptionalString(arguments, "payloadJson");

        StatechartDecisionResult result = await handler
            .ChooseTransitionAsync(session.Registration.SessionId, transitionEvent, payloadJson, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.StatechartDecisionResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private async Task<McpToolCallResult> ExecuteWriteArtifactAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        IArtifactStore? store = session.Registration.ArtifactStore ?? _artifactStore;
        if (store is null)
        {
            return McpToolCallResult.Text("Artifact store is not configured.", isError: true);
        }

        string name = GetRequiredString(arguments, "name");
        string contentType = GetRequiredString(arguments, "contentType");
        string content = GetRequiredString(arguments, "content");
        string scope = GetArtifactScope(session);
        string createdBy = session.Registration.AgentSlug ?? session.Registration.SessionId.Value;

        ArtifactMetadata metadata = await store
            .WriteAsync(scope, name, contentType, content, createdBy, ct)
            .ConfigureAwait(false);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("artifactId", metadata.ArtifactId);
            writer.WriteNumber("bytes", metadata.Bytes);
            writer.WriteString("sha256", metadata.Sha256);
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private async Task<McpToolCallResult> ExecuteReadArtifactAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        IArtifactStore? store = session.Registration.ArtifactStore ?? _artifactStore;
        if (store is null)
        {
            return McpToolCallResult.Text("Artifact store is not configured.", isError: true);
        }

        string name = GetRequiredString(arguments, "name");
        ArtifactEntry? entry = await store
            .ReadAsync(GetArtifactScope(session), name, ct)
            .ConfigureAwait(false);

        if (entry is null)
        {
            return McpToolCallResult.Text($"Artifact '{name}' was not found.", isError: true);
        }

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("content", entry.Content);
            writer.WriteString("contentType", entry.Metadata.ContentType);
            writer.WriteString("sha256", entry.Metadata.Sha256);
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private async Task<McpToolCallResult> ExecuteListArtifactsAsync(
        RegisteredSession session,
        CancellationToken ct)
    {
        IArtifactStore? store = session.Registration.ArtifactStore ?? _artifactStore;
        if (store is null)
        {
            return McpToolCallResult.Text("Artifact store is not configured.", isError: true);
        }

        IReadOnlyList<ArtifactMetadata> items = await store
            .ListAsync(GetArtifactScope(session), ct)
            .ConfigureAwait(false);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("items");
            writer.WriteStartArray();
            foreach (ArtifactMetadata item in items)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bytes", item.Bytes);
                writer.WriteString("contentType", item.ContentType);
                if (item.CreatedBy is not null)
                {
                    writer.WriteString("createdBy", item.CreatedBy);
                }

                writer.WriteString("name", item.Name);
                writer.WriteString("sha256", item.Sha256);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static async Task<McpToolCallResult> ExecuteCustomToolAsync(
        RegisteredSession session,
        ICustomMcpTool customTool,
        JsonElement arguments,
        CancellationToken ct)
    {
        string argumentsJson = arguments.ValueKind == JsonValueKind.Object
            ? arguments.GetRawText()
            : "{}";

        McpToolCallResult result = await customTool
            .ExecuteAsync(session.Registration.SessionId, argumentsJson, ct)
            .ConfigureAwait(false);

        if (!result.IsError && result.Content.Length > 0 && result.Content[0] is '{' or '[')
        {
            try
            {
                return result with { Content = DeterministicSchemaWriter.CanonicalizeJson(result.Content) };
            }
            catch (JsonException)
            {
                return result;
            }
        }

        return result;
    }

    private static List<McpToolDefinition> BuildToolDefinitions(RegisteredSession session)
    {
        List<McpToolDefinition> tools = [];

        if (session.Packs.Contains(CollaborationPack))
        {
            tools.Add(new McpToolDefinition("send_message", "Routes a governed message to another session or agent.", SendMessageSchema));
            tools.Add(new McpToolDefinition("read_inbox", "Drains unread governed messages delivered to this session.", EmptyObjectSchema));
        }

        if (session.Packs.Contains(SubagentsPack))
        {
            tools.Add(new McpToolDefinition("spawn_subagent", "Creates a fresh child subagent session for an agent package.", SpawnSubagentSchema));
            tools.Add(new McpToolDefinition("fork_subagent", "Forks the current session onto a new isolated branch.", ForkSubagentSchema));
            tools.Add(new McpToolDefinition("spawn_parallel", "Enqueues multiple child subagents concurrently.", SpawnParallelSchema));
            tools.Add(new McpToolDefinition("await_subagents", "Records a durable wait for child subagents and yields cleanly.", AwaitSubagentsSchema));
        }

        if (session.Packs.Contains(HumanGatesPack))
        {
            tools.Add(new McpToolDefinition("ask_human", "Asks a human responder a question and yields cleanly.", AskHumanSchema));
            tools.Add(new McpToolDefinition("submit_plan", "Stores a plan artifact, requests approval, and yields cleanly.", SubmitPlanSchema));
            tools.Add(new McpToolDefinition("request_approval", "Requests human approval for a sensitive action and yields cleanly.", RequestApprovalSchema));
        }

        if (session.Packs.Contains(StatechartPack))
        {
            tools.Add(new McpToolDefinition("choose_transition", "Evaluates a guarded statechart transition synchronously.", ChooseTransitionSchema));
        }

        if (session.Packs.Contains(ArtifactsPack))
        {
            tools.Add(new McpToolDefinition("write_artifact", "Persists a named handoff artifact in the current run scope.", WriteArtifactSchema));
            tools.Add(new McpToolDefinition("read_artifact", "Reads a named artifact from the current run scope.", ReadArtifactSchema));
            tools.Add(new McpToolDefinition("list_artifacts", "Lists all artifacts stored in the current run scope.", EmptyObjectSchema));
        }

        if (session.Packs.Contains(CustomPack))
        {
            foreach (ICustomMcpTool tool in session.CustomTools.Values)
            {
                tools.Add(new McpToolDefinition(tool.Name, tool.Description, tool.InputSchemaJson));
            }
        }

        tools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return tools;
    }

    private static async Task WriteInitializeResultAsync(
        HttpResponse response,
        string idRawJson,
        CancellationToken ct)
    {
        const string resultJson =
            """{"capabilities":{"tools":{"listChanged":false}},"protocolVersion":"2026-07-28","serverInfo":{"name":"AgentSdk.Mcp","version":"1.0.0"}}""";
        await WriteJsonRpcResultRawAsync(response, idRawJson, resultJson, ct).ConfigureAwait(false);
    }

    private static async Task WriteToolsListResultAsync(
        HttpResponse response,
        string idRawJson,
        RegisteredSession session,
        CancellationToken ct)
    {
        List<McpToolDefinition> tools = BuildToolDefinitions(session);
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            writer.WriteRawValue(idRawJson);
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (McpToolDefinition tool in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("description", tool.Description);
                writer.WritePropertyName("inputSchema");
                using (JsonDocument schemaDoc = JsonDocument.Parse(tool.InputSchemaJson))
                {
                    DeterministicSchemaWriter.WriteCanonicalElement(writer, schemaDoc.RootElement);
                }

                writer.WriteString("name", tool.Name);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        byte[] canonical = DeterministicSchemaWriter.CanonicalizeUtf8(buffer.WrittenSpan);
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.Body.WriteAsync(canonical, ct).ConfigureAwait(false);
    }

    private static async Task WriteToolCallResultAsync(
        HttpResponse response,
        string idRawJson,
        McpToolCallResult result,
        CancellationToken ct)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            writer.WriteRawValue(idRawJson);
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            writer.WritePropertyName("content");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("text", result.Content);
            writer.WriteString("type", "text");
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteBoolean("isError", result.IsError);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.Body.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonRpcResultRawAsync(
        HttpResponse response,
        string idRawJson,
        string resultRawJson,
        CancellationToken ct)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            writer.WriteRawValue(idRawJson);
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("result");
            writer.WriteRawValue(resultRawJson);
            writer.WriteEndObject();
        }

        byte[] canonical = DeterministicSchemaWriter.CanonicalizeUtf8(buffer.WrittenSpan);
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.Body.WriteAsync(canonical, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonRpcErrorAsync(
        HttpResponse response,
        string? idRawJson,
        int code,
        string message,
        CancellationToken ct)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.WritePropertyName("id");
            if (idRawJson is not null)
            {
                writer.WriteRawValue(idRawJson);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteString("jsonrpc", "2.0");
            writer.WriteEndObject();
        }

        response.ContentType = "application/json";
        await response.Body.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    private bool TryAuthenticate(HttpContext context, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RegisteredSession? session)
    {
        if (!IsValidLoopbackHost(context.Request.Host))
        {
            session = null;
            return false;
        }

        if (context.Request.RouteValues["token"] is string token &&
            token.Length > 0 &&
            _sessions.TryGetValue(token, out session))
        {
            return true;
        }

        session = null;
        return false;
    }

    private bool IsValidLoopbackHost(HostString host)
    {
        if (_baseUri is null)
        {
            return true;
        }

        if (!host.HasValue)
        {
            return false;
        }

        int expectedPort = _baseUri.Port;
        bool portMatches = host.Port == expectedPort || (_baseUri.IsDefaultPort && !host.Port.HasValue);
        if (!portMatches)
        {
            return false;
        }

        string hostName = host.Host;
        return string.Equals(hostName, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostName, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostName, "::1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostName, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetArtifactScope(RegisteredSession session) =>
        session.Registration.RunId?.Value ?? session.Registration.SessionId.Value;

    private static string FormatYieldDirective(string? handlerMessage, string fallback)
    {
        string body = string.IsNullOrWhiteSpace(handlerMessage) ? fallback : handlerMessage.Trim();
        if (body.StartsWith(YieldWaitPrefix, StringComparison.Ordinal))
        {
            return body.Contains(YieldWaitSuffix, StringComparison.Ordinal)
                ? body
                : $"{body} {YieldWaitSuffix}";
        }

        return $"{YieldWaitPrefix} {body} {YieldWaitSuffix}";
    }

    private static string GenerateToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private async Task<byte[]?> TryReadBoundedMcpRequestAsync(HttpContext context)
    {
        try
        {
            if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > _gatewayOptions.MaxRequestBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonRpcErrorAsync(context.Response, null, -32600, "Request payload exceeds maximum allowed size.", context.RequestAborted)
                    .ConfigureAwait(false);
                return null;
            }

            return await McpGateway.ReadBoundedStreamBytesAsync(
                context.Request.Body,
                _gatewayOptions.MaxRequestBodyBytes,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (McpGateway.PayloadTooLargeException)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await WriteJsonRpcErrorAsync(context.Response, null, -32600, "Request payload exceeds maximum allowed size.", context.RequestAborted)
                .ConfigureAwait(false);
            return null;
        }
    }

    private static string GetRequiredString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propertyName, out JsonElement prop) &&
            prop.ValueKind == JsonValueKind.String &&
            prop.GetString() is { } value)
        {
            return value;
        }

        throw new ArgumentException($"Missing required string parameter '{propertyName}'.", propertyName);
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propertyName, out JsonElement prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static bool GetOptionalBoolean(JsonElement obj, string propertyName, bool defaultValue)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propertyName, out JsonElement prop) &&
            prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.GetBoolean();
        }

        return defaultValue;
    }

    private static int? GetOptionalInt32(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propertyName, out JsonElement prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out int value))
        {
            return value;
        }

        return null;
    }

    private static List<string>? GetOptionalStringArray(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty(propertyName, out JsonElement prop) ||
            prop.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> items = [];
        foreach (JsonElement element in prop.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } value)
            {
                items.Add(value);
            }
        }

        return items;
    }

    private static List<HumanQuestionOption>? ParseQuestionOptions(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty("options", out JsonElement prop) ||
            prop.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<HumanQuestionOption> options = [];
        foreach (JsonElement item in prop.EnumerateArray())
        {
            options.Add(new HumanQuestionOption(
                Id: GetRequiredString(item, "id"),
                Label: GetRequiredString(item, "label"),
                Description: GetOptionalString(item, "description")));
        }

        return options;
    }

    private sealed class RegisteredSession(
        SessionCapabilityRegistration registration,
        HashSet<string> packs,
        Dictionary<string, ICustomMcpTool> customTools,
        Dictionary<string, McpGatewayUpstream> upstreams)
    {
        public SessionCapabilityRegistration Registration { get; } = registration;
        public HashSet<string> Packs { get; } = packs;
        public Dictionary<string, ICustomMcpTool> CustomTools { get; } = customTools;
        public Dictionary<string, McpGatewayUpstream> Upstreams { get; } = upstreams;
    }
}
