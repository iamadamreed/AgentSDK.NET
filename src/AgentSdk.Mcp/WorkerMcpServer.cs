using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IO;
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

    /// <summary>Tool pack name for guarded Behavior Tree decision tools.</summary>
    public const string BehaviorTreePack = "behavior_tree";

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

    private const string McpPathPrefix = "/mcp/";
    private const string McpCustomPathPrefix = "/mcp-custom/";
    private const string ReservedWorkerServerName = "agentsdk-worker";

    private static readonly object SessionItemKey = new();

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly ConcurrentDictionary<string, RegisteredSession> _sessions = new(StringComparer.Ordinal);
    private readonly IArtifactStore? _artifactStore;
    private readonly ICollaborationBusHandler? _collaborationHandler;
    private readonly ISubagentBusHandler? _subagentHandler;
    private readonly IHumanGateBusHandler? _humanGateHandler;
    private readonly IBehaviorDecisionHandler? _behaviorHandler;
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
    /// <param name="behaviorHandler">Optional server-level Behavior Tree decision handler.</param>
    /// <param name="credentialResolver">Optional credential resolver for gateway secret header injection.</param>
    /// <param name="gatewayHttpClient">Optional HTTP client for upstream gateway requests (caller-owned).</param>
    /// <param name="timeProvider">Optional time provider.</param>
    /// <param name="gatewayOptions">Optional security and request/response size limit options for the embedded gateway and server.</param>
    public WorkerMcpServer(
        IArtifactStore? artifactStore = null,
        ICollaborationBusHandler? collaborationHandler = null,
        ISubagentBusHandler? subagentHandler = null,
        IHumanGateBusHandler? humanGateHandler = null,
        IBehaviorDecisionHandler? behaviorHandler = null,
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
        _behaviorHandler = behaviorHandler;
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

    internal bool HasArtifactStore => _artifactStore is not null;

    internal bool HasCollaborationHandler => _collaborationHandler is not null;

    internal bool HasSubagentHandler => _subagentHandler is not null;

    internal bool HasHumanGateHandler => _humanGateHandler is not null;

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
        app.MapMcp("/mcp-custom/{token}/{serverName}");
        app.MapMethods("/mcp-gateway/{token}/{serverName}", ["GET", "POST", "DELETE"], HandleGatewayAsync);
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

        BuildCustomServers(
            registration.CustomServers,
            upstreams,
            baseUri,
            token,
            out Dictionary<string, RegisteredCustomServer> customServers,
            out Dictionary<string, Uri> customServerUris);

        ListToolsResult listToolsResult = WorkerToolPackDispatcher.BuildListToolsResult(packs, customTools);
        RegisteredSession registered = new(registration, packs, customTools, upstreams, customServers, listToolsResult);
        _sessions[token] = registered;

        Uri workerUri = new(baseUri, $"mcp/{token}");
        return new SessionMcpBinding(token, registration.SessionId, workerUri, gatewayUris)
        {
            CustomServerUris = customServerUris,
        };
    }

    private static void BuildCustomServers(
        IReadOnlyList<NamedCustomMcpServer> registrations,
        Dictionary<string, McpGatewayUpstream> upstreams,
        Uri baseUri,
        string token,
        out Dictionary<string, RegisteredCustomServer> customServers,
        out Dictionary<string, Uri> customServerUris)
    {
        customServers = new(StringComparer.Ordinal);
        customServerUris = new(StringComparer.Ordinal);

        foreach (NamedCustomMcpServer server in registrations)
        {
            ArgumentNullException.ThrowIfNull(server, nameof(registrations));
            ArgumentException.ThrowIfNullOrWhiteSpace(server.Name, nameof(registrations));

            if (string.Equals(server.Name, ReservedWorkerServerName, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Custom MCP server name '{server.Name}' is reserved.", nameof(registrations));
            }

            if (upstreams.ContainsKey(server.Name))
            {
                throw new ArgumentException($"Custom MCP server name '{server.Name}' collides with an upstream server.", nameof(registrations));
            }

            if (customServers.ContainsKey(server.Name))
            {
                throw new ArgumentException($"Duplicate custom MCP server name '{server.Name}'.", nameof(registrations));
            }

            Dictionary<string, ICustomMcpTool> serverTools = new(StringComparer.Ordinal);
            foreach (ICustomMcpTool tool in server.Tools)
            {
                serverTools[tool.Name] = tool;
            }

            ListToolsResult serverListTools = WorkerToolPackDispatcher.BuildCustomServerListToolsResult(serverTools);
            customServers[server.Name] = new RegisteredCustomServer(serverTools, serverListTools);
            customServerUris[server.Name] = new Uri(
                baseUri,
                $"mcp-custom/{token}/{Uri.EscapeDataString(server.Name)}");
        }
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
        bool isCustomRoute = path.StartsWith(McpCustomPathPrefix, StringComparison.Ordinal);
        if (!isCustomRoute && !path.StartsWith(McpPathPrefix, StringComparison.Ordinal))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        string prefix = isCustomRoute ? McpCustomPathPrefix : McpPathPrefix;
        if (!TryAuthenticateByPath(context, path, prefix, out RegisteredSession? session, out ReadOnlySpan<char> rest))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        RegisteredCustomServer? customServer = null;
        if (isCustomRoute && !TryResolveCustomServer(session, rest, out customServer))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Items[SessionItemKey] = new McpRouteContext(session, customServer);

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
        RecyclableMemoryStream? requestStream = await TryReadBoundedMcpRequestAsync(context).ConfigureAwait(false);
        if (requestStream is null)
        {
            return;
        }

        await using (requestStream.ConfigureAwait(false))
        {
            string acceptHeader = context.Request.Headers.Accept.ToString();
            bool callerAcceptsSse = acceptHeader.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
            bool callerAcceptsJson = acceptHeader.Contains("application/json", StringComparison.OrdinalIgnoreCase);
            if (!callerAcceptsSse || !callerAcceptsJson)
            {
                context.Request.Headers.Accept = "application/json, text/event-stream";
            }

            bool isLegacyEnvelope = McpLegacyProtocolAdapter.TryAdaptLegacyRequest(
                context,
                requestStream,
                out bool isLegacyInitialize,
                out string? initIdRawJson,
                out RecyclableMemoryStream? adaptedRequestStream);
            try
            {
                if (isLegacyInitialize)
                {
                    await McpLegacyProtocolAdapter.WriteLegacyInitializeResponseAsync(
                        context.Response,
                        initIdRawJson!,
                        context.RequestAborted).ConfigureAwait(false);
                    return;
                }

                RecyclableMemoryStream forwardStream = adaptedRequestStream ?? requestStream;
                await ForwardAdaptedRequestAsync(
                    context, next, forwardStream, callerAcceptsSse, isLegacyEnvelope).ConfigureAwait(false);
            }
            finally
            {
                if (adaptedRequestStream is not null)
                {
                    await adaptedRequestStream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task ForwardAdaptedRequestAsync(
        HttpContext context,
        RequestDelegate next,
        RecyclableMemoryStream forwardStream,
        bool callerAcceptsSse,
        bool isLegacyEnvelope)
    {
        forwardStream.Position = 0;
        context.Request.Body = forwardStream;
        context.Request.ContentLength = forwardStream.Length;

        Stream originalBody = context.Response.Body;
        RecyclableMemoryStream responseBuffer = McpRecyclableStreams.Manager.GetStream("mcp.response");
        await using (responseBuffer.ConfigureAwait(false))
        {
            context.Response.Body = responseBuffer;
            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                context.Response.Body = originalBody;
            }

            await McpLegacyProtocolAdapter.WriteAdaptedMcpResponseAsync(
                context,
                responseBuffer,
                callerAcceptsSse,
                isLegacyEnvelope,
                originalBody).ConfigureAwait(false);
        }
    }

    private Task ConfigureMcpSessionAsync(
        HttpContext httpContext,
        McpServerOptions mcpOptions,
        CancellationToken ct)
    {
        if (!httpContext.Items.TryGetValue(SessionItemKey, out object? item)
            || item is not McpRouteContext routeContext)
        {
            throw new InvalidOperationException("Authenticated session context is missing for MCP request.");
        }

        ListToolsResult listTools = routeContext.CustomServer?.ListToolsResult ?? routeContext.Session.ListToolsResult;
        mcpOptions.ProtocolVersion = ProtocolVersion;
        mcpOptions.ServerInfo = new Implementation { Name = "AgentSdk.Mcp", Version = "1.0.0" };
        mcpOptions.Capabilities = new ServerCapabilities
        {
            Tools = new ToolsCapability { ListChanged = false },
        };
        mcpOptions.Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(listTools),
            CallToolHandler = (request, cancellationToken) => HandleMcpCallToolAsync(routeContext, request, cancellationToken),
        };

        return Task.CompletedTask;
    }

    private async ValueTask<CallToolResult> HandleMcpCallToolAsync(
        McpRouteContext routeContext,
        RequestContext<CallToolRequestParams> request,
        CancellationToken ct)
    {
        string? toolName = request.Params?.Name;
        if (string.IsNullOrEmpty(toolName))
        {
            throw new McpProtocolException("Missing required 'name' parameter.", McpErrorCode.InvalidParams);
        }

        IReadOnlyDictionary<string, JsonElement>? arguments = request.Params!.Arguments is { } args
            ? (IReadOnlyDictionary<string, JsonElement>)args
            : null;
        RegisteredSession session = routeContext.Session;
        McpToolCallResult? result = routeContext.CustomServer is { } customServer
            ? await WorkerToolPackDispatcher.ExecuteCustomServerToolAsync(
                session.Registration,
                customServer.Tools,
                toolName,
                arguments,
                ct).ConfigureAwait(false)
            : await WorkerToolPackDispatcher.ExecuteAuthorizedToolAsync(
                session.Registration,
                session.Packs,
                session.CustomTools,
                toolName,
                arguments,
                _artifactStore,
                _collaborationHandler,
                _subagentHandler,
                _humanGateHandler,
                _behaviorHandler,
                GetStatus,
                ct).ConfigureAwait(false);

        if (result is null)
        {
            string scope = routeContext.CustomServer is null ? "session" : "custom server";
            throw new McpProtocolException(
                $"Tool '{toolName}' is not available for this {scope}.",
                McpErrorCode.MethodNotFound);
        }

        return ToProtocolCallToolResult(result);
    }

    private static CallToolResult ToProtocolCallToolResult(McpToolCallResult result)
    {
        if (result.Blocks is not { Count: > 0 } blocks)
        {
            return new CallToolResult
            {
                IsError = result.IsError,
                Content = [new TextContentBlock { Text = result.Content }],
            };
        }

        ContentBlock[] content = new ContentBlock[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            McpContentBlock block = blocks[i];
            content[i] = block.Kind switch
            {
                McpContentKind.Image => new ImageContentBlock
                {
                    Data = Encoding.UTF8.GetBytes(block.Base64Data ?? string.Empty),
                    MimeType = block.MimeType ?? string.Empty,
                },
                _ => new TextContentBlock { Text = block.Text ?? string.Empty },
            };
        }

        return new CallToolResult
        {
            IsError = result.IsError,
            Content = content,
        };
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

    private bool TryAuthenticateByPath(
        HttpContext context,
        string path,
        string prefix,
        [NotNullWhen(true)] out RegisteredSession? session,
        out ReadOnlySpan<char> remainingPath)
    {
        if (!IsValidLoopbackHost(context.Request.Host))
        {
            session = null;
            remainingPath = default;
            return false;
        }

        ReadOnlySpan<char> afterPrefix = path.AsSpan(prefix.Length);
        int slashIndex = afterPrefix.IndexOf('/');
        ReadOnlySpan<char> tokenSpan = slashIndex >= 0 ? afterPrefix[..slashIndex] : afterPrefix;
        remainingPath = slashIndex >= 0 ? afterPrefix[(slashIndex + 1)..] : default;
        if (!tokenSpan.IsEmpty && _sessions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(tokenSpan, out session))
        {
            return true;
        }

        session = null;
        return false;
    }

    private static bool TryResolveCustomServer(
        RegisteredSession session,
        ReadOnlySpan<char> remainingPath,
        [NotNullWhen(true)] out RegisteredCustomServer? customServer)
    {
        if (remainingPath.IsEmpty)
        {
            customServer = null;
            return false;
        }

        int slashIndex = remainingPath.IndexOf('/');
        ReadOnlySpan<char> rawServerSpan = slashIndex >= 0 ? remainingPath[..slashIndex] : remainingPath;
        if (rawServerSpan.IsEmpty)
        {
            customServer = null;
            return false;
        }

        string serverName = Uri.UnescapeDataString(rawServerSpan.ToString());
        return session.CustomServers.TryGetValue(serverName, out customServer);
    }

    private bool TryAuthenticate(HttpContext context, [NotNullWhen(true)] out RegisteredSession? session)
    {
        if (!IsValidLoopbackHost(context.Request.Host))
        {
            session = null;
            return false;
        }

        if (context.Request.RouteValues["token"] is string token
            && token.Length > 0
            && _sessions.TryGetValue(token, out session))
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

    private static string GenerateToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private async Task<RecyclableMemoryStream?> TryReadBoundedMcpRequestAsync(HttpContext context)
    {
        try
        {
            if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > _gatewayOptions.MaxRequestBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32600, "Request payload exceeds maximum allowed size.", context.RequestAborted)
                    .ConfigureAwait(false);
                return null;
            }

            return await McpGateway.ReadBoundedStreamAsync(
                context.Request.Body,
                _gatewayOptions.MaxRequestBodyBytes,
                "mcp.request",
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (McpGateway.PayloadTooLargeException)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32600, "Request payload exceeds maximum allowed size.", context.RequestAborted)
                .ConfigureAwait(false);
            return null;
        }
    }

    private sealed record McpRouteContext(
        RegisteredSession Session,
        RegisteredCustomServer? CustomServer);

    private sealed class RegisteredCustomServer(
        Dictionary<string, ICustomMcpTool> tools,
        ListToolsResult listToolsResult)
    {
        public Dictionary<string, ICustomMcpTool> Tools { get; } = tools;
        public ListToolsResult ListToolsResult { get; } = listToolsResult;
    }

    private sealed class RegisteredSession(
        SessionCapabilityRegistration registration,
        HashSet<string> packs,
        Dictionary<string, ICustomMcpTool> customTools,
        Dictionary<string, McpGatewayUpstream> upstreams,
        Dictionary<string, RegisteredCustomServer> customServers,
        ListToolsResult listToolsResult)
    {
        public SessionCapabilityRegistration Registration { get; } = registration;
        public HashSet<string> Packs { get; } = packs;
        public Dictionary<string, ICustomMcpTool> CustomTools { get; } = customTools;
        public Dictionary<string, McpGatewayUpstream> Upstreams { get; } = upstreams;
        public Dictionary<string, RegisteredCustomServer> CustomServers { get; } = customServers;
        public ListToolsResult ListToolsResult { get; } = listToolsResult;
    }
}
