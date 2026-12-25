using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.ServerSentEvents;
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
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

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
public sealed class WorkerMcpServer : IMcpStatusProvider, IAsyncDisposable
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

    /// <summary>Tool pack name for MCP diagnostics tools.</summary>
    public const string DiagnosticsPack = "diagnostics";

    /// <summary>MCP protocol version implemented by this server.</summary>
    public const string ProtocolVersion = "2026-07-28";

    /// <summary>Prefix emitted by yield-and-hibernate tool results.</summary>
    public const string YieldWaitPrefix = "__YIELD_WAIT__:";

    private const string YieldWaitSuffix = "End turn cleanly now.";

    private const string McpPathPrefix = "/mcp/";

    private static readonly object SessionItemKey = new();

    private const string EmptyObjectSchema = """{"additionalProperties":false,"properties":{},"type":"object"}""";

    private const string BroadcastStatusSchema =
        """{"additionalProperties":false,"properties":{"progressPct":{"maximum":100,"minimum":0,"type":"integer"},"status":{"type":"string"},"summary":{"type":"string"}},"required":["status","summary"],"type":"object"}""";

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

    /// <inheritdoc />
    public McpStatusSnapshot GetStatus()
    {
        SortedSet<string> upstreamNames = new(StringComparer.Ordinal);
        int activeCount = 0;

        foreach (RegisteredSession session in _sessions.Values)
        {
            activeCount++;
            foreach (string upstreamName in session.Upstreams.Keys)
            {
                upstreamNames.Add(upstreamName);
            }
        }

        bool isRunning = Volatile.Read(ref _baseUri) is not null && Volatile.Read(ref _disposed) == 0;
        return new McpStatusSnapshot(
            IsRunning: isRunning,
            ProtocolVersion: ProtocolVersion,
            ActiveSessionCount: activeCount,
            RegisteredUpstreamNames: [.. upstreamNames]);
    }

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

            WebApplication app = BuildWebApplication();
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

    private WebApplication BuildWebApplication()
    {
        // Empty builder avoids slow slim-builder/full-host startup overhead on macOS net10.0.
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRoutingCore();
        builder.Services.AddLogging(static b => b.ClearProviders());
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, 0));

        builder.Services
            .AddMcpServer(options =>
            {
                options.ProtocolVersion = ProtocolVersion;
                options.ServerInfo = new Implementation { Name = "AgentSdk.Mcp", Version = "1.0.0" };
                options.Capabilities = new ServerCapabilities
                {
                    Tools = new ToolsCapability { ListChanged = false },
                };
            })
            .WithHttpTransport(transport =>
            {
                transport.SessionMode = HttpServerSessionMode.Stateless;
                transport.TimeProvider = _timeProvider;
                transport.ConfigureSessionOptions = ConfigureMcpSessionAsync;
            });

        WebApplication app = builder.Build();
        app.Use(GuardAndAdaptMcpEndpointAsync);
        app.MapMcp("/mcp/{token}");
        app.MapMethods("/mcp-gateway/{token}/{serverName}", ["GET", "POST", "DELETE"], new RequestDelegate(HandleGatewayAsync));
        return app;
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

    private async Task GuardAndAdaptMcpEndpointAsync(HttpContext context, RequestDelegate next)
    {
        string path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith(McpPathPrefix, StringComparison.Ordinal))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!TryAuthenticateByPath(context, path, out RegisteredSession? session))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        context.Items[SessionItemKey] = session;

        // Stateless 2026-07-28 transport: no server-side SSE GET stream or session state to delete.
        if (HttpMethods.IsDelete(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST, DELETE";
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        await HandleAdaptedMcpPostAsync(context, next).ConfigureAwait(false);
    }

    private async Task HandleAdaptedMcpPostAsync(HttpContext context, RequestDelegate next)
    {
        byte[]? requestBytes = await TryReadBoundedMcpRequestAsync(context).ConfigureAwait(false);
        if (requestBytes is null)
        {
            return;
        }

        string acceptHeader = context.Request.Headers.Accept.ToString();
        bool callerAcceptsSse = acceptHeader.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        bool callerAcceptsJson = acceptHeader.Contains("application/json", StringComparison.OrdinalIgnoreCase);
        if (!callerAcceptsSse || !callerAcceptsJson)
        {
            context.Request.Headers.Accept = "application/json, text/event-stream";
        }

        if (TryHandleLegacyInitialize(context, requestBytes, out string? initIdRawJson))
        {
            await WriteLegacyInitializeResponseAsync(context.Response, initIdRawJson!, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        bool isLegacyEnvelope = !context.Request.Headers.ContainsKey("MCP-Protocol-Version");
        byte[] forwardBytes = isLegacyEnvelope
            ? AdaptLegacyRequestEnvelope(context, requestBytes)
            : requestBytes;
        context.Request.Body = new MemoryStream(forwardBytes, writable: false);
        context.Request.ContentLength = forwardBytes.Length;

        Stream originalBody = context.Response.Body;
        using MemoryStream responseBuffer = new();
        context.Response.Body = responseBuffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        await WriteAdaptedMcpResponseAsync(context, responseBuffer, callerAcceptsSse, isLegacyEnvelope, originalBody)
            .ConfigureAwait(false);
    }

    private static bool TryHandleLegacyInitialize(
        HttpContext context,
        byte[] requestBytes,
        out string? idRawJson)
    {
        idRawJson = null;
        if (context.Request.Headers.ContainsKey("MCP-Protocol-Version"))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBytes);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("method", out JsonElement methodProp) ||
                !string.Equals(methodProp.GetString(), "initialize", StringComparison.Ordinal) ||
                !root.TryGetProperty("id", out JsonElement idProp))
            {
                return false;
            }

            idRawJson = idProp.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task WriteLegacyInitializeResponseAsync(
        HttpResponse response,
        string idRawJson,
        CancellationToken ct)
    {
        const string resultJson =
            """{"capabilities":{"tools":{"listChanged":false}},"protocolVersion":"2026-07-28","serverInfo":{"name":"AgentSdk.Mcp","version":"1.0.0"}}""";

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            writer.WriteRawValue(idRawJson);
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("result");
            writer.WriteRawValue(resultJson);
            writer.WriteEndObject();
        }

        byte[] canonical = DeterministicSchemaWriter.CanonicalizeUtf8(buffer.WrittenSpan);
        response.StatusCode = StatusCodes.Status200OK;
        response.Headers["MCP-Protocol-Version"] = ProtocolVersion;
        response.ContentType = "application/json";
        response.ContentLength = canonical.Length;
        await response.Body.WriteAsync(canonical, ct).ConfigureAwait(false);
    }

    private static byte[] AdaptLegacyRequestEnvelope(HttpContext context, byte[] requestBytes)
    {
        if (context.Request.Headers.ContainsKey("MCP-Protocol-Version"))
        {
            return requestBytes;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBytes);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("method", out JsonElement methodProp) ||
                methodProp.ValueKind != JsonValueKind.String ||
                methodProp.GetString() is not { Length: > 0 } method ||
                HasProtocolVersionMeta(root))
            {
                return requestBytes;
            }

            ApplyLegacyMcpHeaders(context.Request.Headers, root, method);
            return InjectProtocolVersionMeta(root);
        }
        catch (JsonException)
        {
            return requestBytes;
        }
    }

    private static bool HasProtocolVersionMeta(JsonElement root) =>
        root.TryGetProperty("params", out JsonElement paramsProp) &&
        paramsProp.ValueKind == JsonValueKind.Object &&
        paramsProp.TryGetProperty("_meta", out JsonElement metaProp) &&
        metaProp.ValueKind == JsonValueKind.Object &&
        metaProp.TryGetProperty("io.modelcontextprotocol/protocolVersion", out _);

    private static void ApplyLegacyMcpHeaders(IHeaderDictionary headers, JsonElement root, string method)
    {
        headers["MCP-Protocol-Version"] = ProtocolVersion;
        if (!headers.ContainsKey("Mcp-Method"))
        {
            headers["Mcp-Method"] = method;
        }

        if (string.Equals(method, "tools/call", StringComparison.Ordinal) &&
            !headers.ContainsKey("Mcp-Name") &&
            root.TryGetProperty("params", out JsonElement paramsProp) &&
            paramsProp.ValueKind == JsonValueKind.Object &&
            paramsProp.TryGetProperty("name", out JsonElement nameProp) &&
            nameProp.ValueKind == JsonValueKind.String &&
            nameProp.GetString() is { Length: > 0 } toolName)
        {
            headers["Mcp-Name"] = toolName;
        }
    }

    private static byte[] InjectProtocolVersionMeta(JsonElement root)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            bool wroteParams = false;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "params", StringComparison.Ordinal))
                {
                    prop.WriteTo(writer);
                    continue;
                }

                wroteParams = true;
                writer.WritePropertyName("params");
                WriteParamsWithMeta(writer, prop.Value);
            }

            if (!wroteParams)
            {
                writer.WritePropertyName("params");
                WriteParamsWithMeta(writer, default);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteParamsWithMeta(Utf8JsonWriter writer, JsonElement paramsElement)
    {
        writer.WriteStartObject();
        bool wroteMeta = false;
        if (paramsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in paramsElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "_meta", StringComparison.Ordinal))
                {
                    prop.WriteTo(writer);
                    continue;
                }

                wroteMeta = true;
                writer.WritePropertyName("_meta");
                WriteMetaWithProtocolFields(writer, prop.Value);
            }
        }

        if (!wroteMeta)
        {
            writer.WritePropertyName("_meta");
            WriteMetaWithProtocolFields(writer, default);
        }

        writer.WriteEndObject();
    }

    private static void WriteMetaWithProtocolFields(Utf8JsonWriter writer, JsonElement metaElement)
    {
        writer.WriteStartObject();
        bool hasVersion = false;
        bool hasCapabilities = false;
        if (metaElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in metaElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "io.modelcontextprotocol/protocolVersion", StringComparison.Ordinal))
                {
                    hasVersion = true;
                }
                else if (string.Equals(prop.Name, "io.modelcontextprotocol/clientCapabilities", StringComparison.Ordinal))
                {
                    hasCapabilities = true;
                }

                prop.WriteTo(writer);
            }
        }

        if (!hasVersion)
        {
            writer.WriteString("io.modelcontextprotocol/protocolVersion", ProtocolVersion);
        }

        if (!hasCapabilities)
        {
            writer.WritePropertyName("io.modelcontextprotocol/clientCapabilities");
            writer.WriteStartObject();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static async Task WriteAdaptedMcpResponseAsync(
        HttpContext context,
        MemoryStream responseBuffer,
        bool callerAcceptsSse,
        bool isLegacyEnvelope,
        Stream originalBody)
    {
        string contentType = context.Response.ContentType ?? string.Empty;
        bool isSse = contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
        bool isJson = contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);

        if (isLegacyEnvelope &&
            context.Response.StatusCode == StatusCodes.Status404NotFound &&
            responseBuffer.Length > 0 &&
            (isSse || isJson))
        {
            // ModelContextProtocol.AspNetCore 2.5.0 maps -32601 to HTTP 404 in 2026-07-28 mode;
            // preserve HTTP 200 JSON-RPC error envelope for legacy callers without MCP-Protocol-Version.
            context.Response.StatusCode = StatusCodes.Status200OK;
        }

        if (context.Response.StatusCode == StatusCodes.Status200OK)
        {
            context.Response.Headers["MCP-Protocol-Version"] = ProtocolVersion;
        }

        if (responseBuffer.Length == 0)
        {
            return;
        }

        if (isSse && !callerAcceptsSse)
        {
            await WriteSseAsCanonicalJsonAsync(context.Response, responseBuffer, originalBody, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (isSse)
        {
            await WriteCanonicalSseAsync(context.Response, responseBuffer, originalBody, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        byte[] raw = responseBuffer.ToArray();
        if (isJson && raw[0] is (byte)'{' or (byte)'[')
        {
            await WriteCanonicalBytesAsync(context.Response, originalBody, raw, "application/json", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        context.Response.ContentLength = raw.Length;
        await originalBody.WriteAsync(raw, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteSseAsCanonicalJsonAsync(
        HttpResponse response,
        MemoryStream responseBuffer,
        Stream originalBody,
        CancellationToken ct)
    {
        responseBuffer.Position = 0;
        string? jsonPayload = null;
        IAsyncEnumerator<SseItem<string>> enumerator = SseParser.Create(responseBuffer).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(enumerator.Current.Data))
                {
                    jsonPayload = enumerator.Current.Data;
                }
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        if (jsonPayload is null)
        {
            byte[] raw = responseBuffer.ToArray();
            response.ContentLength = raw.Length;
            await originalBody.WriteAsync(raw, ct).ConfigureAwait(false);
            return;
        }

        byte[] payloadBytes = Encoding.UTF8.GetBytes(jsonPayload);
        await WriteCanonicalBytesAsync(response, originalBody, payloadBytes, "application/json", ct)
            .ConfigureAwait(false);
    }

    private static async Task WriteCanonicalSseAsync(
        HttpResponse response,
        MemoryStream responseBuffer,
        Stream originalBody,
        CancellationToken ct)
    {
        responseBuffer.Position = 0;
        StringBuilder builder = new();
        IAsyncEnumerator<SseItem<string>> enumerator = SseParser.Create(responseBuffer).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                SseItem<string> item = enumerator.Current;
                if (!string.IsNullOrEmpty(item.EventType) &&
                    !string.Equals(item.EventType, SseParser.EventTypeDefault, StringComparison.Ordinal))
                {
                    builder.Append("event: ").Append(item.EventType).Append('\n');
                }

                if (!string.IsNullOrEmpty(item.EventId))
                {
                    builder.Append("id: ").Append(item.EventId).Append('\n');
                }

                string data = TryCanonicalizeJsonText(item.Data);
                AppendSseDataLines(builder, data);
                builder.Append('\n');
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        byte[] output = Encoding.UTF8.GetBytes(builder.ToString());
        response.ContentType = "text/event-stream";
        response.ContentLength = output.Length;
        await originalBody.WriteAsync(output, ct).ConfigureAwait(false);
    }

    private static void AppendSseDataLines(StringBuilder builder, string data)
    {
        int start = 0;
        while (true)
        {
            int newline = data.IndexOf('\n', start);
            if (newline < 0)
            {
                ReadOnlySpan<char> tail = data.AsSpan(start);
                if (tail.EndsWith("\r", StringComparison.Ordinal))
                {
                    tail = tail[..^1];
                }

                builder.Append("data: ").Append(tail).Append('\n');
                return;
            }

            ReadOnlySpan<char> line = data.AsSpan(start, newline - start);
            if (line.EndsWith("\r", StringComparison.Ordinal))
            {
                line = line[..^1];
            }

            builder.Append("data: ").Append(line).Append('\n');
            start = newline + 1;
        }
    }

    private static string TryCanonicalizeJsonText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text[0] is not ('{' or '['))
        {
            return text;
        }

        try
        {
            return DeterministicSchemaWriter.CanonicalizeJson(text);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static async Task WriteCanonicalBytesAsync(
        HttpResponse response,
        Stream originalBody,
        byte[] raw,
        string contentType,
        CancellationToken ct)
    {
        byte[] output;
        try
        {
            output = raw.Length > 0 && raw[0] is (byte)'{' or (byte)'['
                ? DeterministicSchemaWriter.CanonicalizeUtf8(raw)
                : raw;
        }
        catch (JsonException)
        {
            output = raw;
        }

        response.ContentType = contentType;
        response.ContentLength = output.Length;
        await originalBody.WriteAsync(output, ct).ConfigureAwait(false);
    }

    private Task ConfigureMcpSessionAsync(
        HttpContext httpContext,
        McpServerOptions mcpOptions,
        CancellationToken ct)
    {
        if (!httpContext.Items.TryGetValue(SessionItemKey, out object? item) ||
            item is not RegisteredSession session)
        {
            throw new InvalidOperationException("Authenticated session context is missing for MCP request.");
        }

        mcpOptions.ProtocolVersion = ProtocolVersion;
        mcpOptions.ServerInfo = new Implementation { Name = "AgentSdk.Mcp", Version = "1.0.0" };
        mcpOptions.Capabilities = new ServerCapabilities
        {
            Tools = new ToolsCapability { ListChanged = false },
        };
        mcpOptions.Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(BuildListToolsResult(session)),
            CallToolHandler = (request, cancellationToken) => HandleMcpCallToolAsync(session, request, cancellationToken),
        };

        return Task.CompletedTask;
    }

    private static ListToolsResult BuildListToolsResult(RegisteredSession session)
    {
        List<McpToolDefinition> definitions = BuildToolDefinitions(session);
        List<Tool> tools = new(definitions.Count);
        foreach (McpToolDefinition definition in definitions)
        {
            string canonicalSchema = DeterministicSchemaWriter.CanonicalizeJson(definition.InputSchemaJson);
            using JsonDocument schemaDoc = JsonDocument.Parse(canonicalSchema);
            tools.Add(new Tool
            {
                Name = definition.Name,
                Description = definition.Description,
                InputSchema = schemaDoc.RootElement.Clone(),
            });
        }

        return new ListToolsResult { Tools = tools };
    }

    private async ValueTask<CallToolResult> HandleMcpCallToolAsync(
        RegisteredSession session,
        RequestContext<CallToolRequestParams> request,
        CancellationToken ct)
    {
        string? toolName = request.Params?.Name;
        if (string.IsNullOrEmpty(toolName))
        {
            throw new McpProtocolException("Missing required 'name' parameter.", McpErrorCode.InvalidParams);
        }

        JsonElement arguments = ConvertArgumentsToJsonElement(request.Params?.Arguments);
        McpToolCallResult? result = await ExecuteAuthorizedToolAsync(session, toolName, arguments, ct)
            .ConfigureAwait(false);

        if (result is null)
        {
            throw new McpProtocolException(
                $"Tool '{toolName}' is not available for this session.",
                McpErrorCode.MethodNotFound);
        }

        return new CallToolResult
        {
            IsError = result.IsError,
            Content = [new TextContentBlock { Text = result.Content }],
        };
    }

    private static JsonElement ConvertArgumentsToJsonElement(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return default;
        }

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            foreach (KeyValuePair<string, JsonElement> pair in arguments)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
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
                "broadcast_status" when session.Packs.Contains(CollaborationPack) =>
                    await ExecuteBroadcastStatusAsync(session, arguments, ct).ConfigureAwait(false),
                "read_inbox" when session.Packs.Contains(CollaborationPack) =>
                    await ExecuteReadInboxAsync(session, ct).ConfigureAwait(false),
                "send_message" when session.Packs.Contains(CollaborationPack) =>
                    await ExecuteSendMessageAsync(session, arguments, ct).ConfigureAwait(false),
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
                "mcp_status" when session.Packs.Contains(DiagnosticsPack) =>
                    ExecuteMcpStatus(),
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

    private async Task<McpToolCallResult> ExecuteBroadcastStatusAsync(
        RegisteredSession session,
        JsonElement arguments,
        CancellationToken ct)
    {
        ICollaborationBusHandler? handler = session.Registration.CollaborationHandler ?? _collaborationHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Collaboration bus handler is not configured.", isError: true);
        }

        string status = GetRequiredString(arguments, "status");
        string summary = GetRequiredString(arguments, "summary");
        int? progressPct = GetOptionalInt32(arguments, "progressPct");
        if (progressPct is < 0 or > 100)
        {
            return McpToolCallResult.Text("Parameter 'progressPct' must be between 0 and 100.", isError: true);
        }

        BroadcastStatusResult result = await handler
            .BroadcastStatusAsync(session.Registration.SessionId, status, summary, progressPct, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.BroadcastStatusResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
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

    private McpToolCallResult ExecuteMcpStatus()
    {
        McpStatusSnapshot snapshot = GetStatus();
        string json = JsonSerializer.Serialize(snapshot, McpJsonContext.Default.McpStatusSnapshot);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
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
            tools.Add(new McpToolDefinition("broadcast_status", "Publishes a latest-value status snapshot for this session.", BroadcastStatusSchema));
            tools.Add(new McpToolDefinition("read_inbox", "Drains unread governed messages delivered to this session.", EmptyObjectSchema));
            tools.Add(new McpToolDefinition("send_message", "Routes a governed message to another session or agent.", SendMessageSchema));
        }

        if (session.Packs.Contains(SubagentsPack))
        {
            tools.Add(new McpToolDefinition("await_subagents", "Records a durable wait for child subagents and yields cleanly.", AwaitSubagentsSchema));
            tools.Add(new McpToolDefinition("fork_subagent", "Forks the current session onto a new isolated branch.", ForkSubagentSchema));
            tools.Add(new McpToolDefinition("spawn_parallel", "Enqueues multiple child subagents concurrently.", SpawnParallelSchema));
            tools.Add(new McpToolDefinition("spawn_subagent", "Creates a fresh child subagent session for an agent package.", SpawnSubagentSchema));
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

        if (session.Packs.Contains(DiagnosticsPack))
        {
            tools.Add(new McpToolDefinition("mcp_status", "Returns a diagnostics snapshot of MCP server status and registered upstreams.", EmptyObjectSchema));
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

    private bool TryAuthenticateByPath(
        HttpContext context,
        string path,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RegisteredSession? session)
    {
        if (!IsValidLoopbackHost(context.Request.Host))
        {
            session = null;
            return false;
        }

        ReadOnlySpan<char> afterPrefix = path.AsSpan(McpPathPrefix.Length);
        int slashIndex = afterPrefix.IndexOf('/');
        string token = slashIndex >= 0 ? afterPrefix[..slashIndex].ToString() : afterPrefix.ToString();
        if (token.Length > 0 && _sessions.TryGetValue(token, out session))
        {
            return true;
        }

        session = null;
        return false;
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
