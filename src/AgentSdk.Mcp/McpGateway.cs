using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;
using Microsoft.AspNetCore.Http;

namespace AgentSdk.Mcp;

/// <summary>
/// Loopback HTTP gateway proxy that forwards MCP traffic to upstream Streamable HTTP or Legacy SSE servers,
/// injecting credentials strictly in-memory, enforcing tool filters, bounding body sizes, and emitting
/// deterministically sorted JSON.
/// </summary>
/// <remarks>
/// <para>
/// <b>In-memory credential injection:</b> secret headers configured in <see cref="McpGatewayUpstream.CredentialHeaders"/>
/// are resolved via <see cref="ICredentialResolver"/> solely when constructing outbound HTTP requests;
/// secret values are never written to disk configs or exposed to the model/agent process.
/// </para>
/// <para>
/// <b>SSRF &amp; DNS-rebinding defense:</b> <see cref="CreateSafeHttpHandler"/> disables automatic redirects
/// and validates every resolved IP address against loopback (unless opted in), link-local/IMDS, ULA, and
/// RFC1918 ranges before connecting directly to the validated <see cref="IPAddress"/>.
/// </para>
/// <para>
/// <b>Tool-filter enforcement:</b> when <see cref="McpGatewayUpstream.ToolFilter"/> is present,
/// disallowed or unnamed <c>tools/call</c> requests are rejected locally with JSON-RPC <c>-32601</c> and
/// <c>tools/list</c> responses strip disallowed entries prior to canonical sorting.
/// </para>
/// <para>
/// <b>Why stateless reverse-proxy forwarding (not <c>ModelContextProtocol.Client.McpClient</c>):</b>
/// <c>McpClient</c> with <c>HttpClientTransport</c> manages a stateful client protocol session that performs
/// synthetic <c>initialize</c> round-trips and rewrites JSON-RPC <c>id</c> values. Keeping direct stateless
/// HTTP/SSE forwarding (using the BCL <see cref="SseParser"/> over a byte-bounded stream wrapper) preserves
/// caller JSON-RPC <c>id</c>s verbatim, avoids extra <c>initialize</c> round-trips per forwarded call,
/// enforces pre-flight <c>-32601</c> denials before contacting the upstream, enforces strict <c>413</c> byte
/// caps across both request and SSE streams, blocks cross-origin <c>endpoint</c> SSRF redirects on Legacy SSE
/// upstreams, and canonicalizes JSON payloads via <see cref="DeterministicSchemaWriter"/>.
/// </para>
/// </remarks>
public sealed class McpGateway
{
    private const int ReadChunkSize = 16 * 1024;

    private readonly HttpClient _httpClient;
    private readonly ICredentialResolver? _credentialResolver;
    private readonly McpGatewayOptions _options;
    private readonly IMcpUpstreamTunnel? _upstreamTunnel;

    /// <summary>
    /// Initializes a new <see cref="McpGateway"/> with optional credential injection and security options.
    /// </summary>
    /// <param name="httpClient">HTTP client used for outbound upstream requests.</param>
    /// <param name="credentialResolver">Optional credential resolver for injecting secret headers in-memory.</param>
    /// <param name="options">Optional gateway security and request/response size options.</param>
    public McpGateway(
        HttpClient httpClient,
        ICredentialResolver? credentialResolver,
        McpGatewayOptions? options)
        : this(httpClient, credentialResolver, options, upstreamTunnel: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="McpGateway"/> with optional credential injection, security options,
    /// and a zero-port upstream tunnel (for example Core NATS).
    /// </summary>
    /// <param name="httpClient">HTTP client used for direct outbound upstream requests when no tunnel is configured.</param>
    /// <param name="credentialResolver">Optional credential resolver for injecting secret headers in-memory.</param>
    /// <param name="options">Optional gateway security and request/response size options.</param>
    /// <param name="upstreamTunnel">Optional tunnel transporting MCP calls without direct outbound HTTP.</param>
    public McpGateway(
        HttpClient httpClient,
        ICredentialResolver? credentialResolver = null,
        McpGatewayOptions? options = null,
        IMcpUpstreamTunnel? upstreamTunnel = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        McpGatewayOptions resolved = options ?? new McpGatewayOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resolved.MaxRequestBodyBytes, nameof(options));

        _httpClient = httpClient;
        _credentialResolver = credentialResolver;
        _options = resolved;
        _upstreamTunnel = upstreamTunnel;
    }

    /// <summary>
    /// Creates a hardened <see cref="SocketsHttpHandler"/> with redirects disabled and DNS-rebinding-safe
    /// IP validation applied in <see cref="SocketsHttpHandler.ConnectCallback"/>.
    /// </summary>
    /// <param name="options">Optional gateway options; defaults to denying loopback upstreams.</param>
    /// <returns>A configured <see cref="SocketsHttpHandler"/> instance.</returns>
    public static SocketsHttpHandler CreateSafeHttpHandler(McpGatewayOptions? options = null)
    {
        bool allowLoopback = options?.AllowLoopbackUpstreams ?? false;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = (context, ct) => ConnectValidatedAsync(context.DnsEndPoint, allowLoopback, ct),
        };
    }

    /// <summary>
    /// Proxies a single HTTP MCP request to <paramref name="upstream"/>.
    /// </summary>
    /// <param name="context">Incoming ASP.NET Core HTTP context.</param>
    /// <param name="upstream">Target upstream server configuration.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task HandleAsync(HttpContext context, McpGatewayUpstream upstream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(upstream);

        if (_upstreamTunnel is null && !IsAllowedScheme(upstream.Endpoint))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, null, -32600, "Upstream endpoint scheme must be http or https.", ct)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            if (_upstreamTunnel is not null)
            {
                await HandleViaTunnelAsync(context, upstream, _upstreamTunnel, ct).ConfigureAwait(false);
                return;
            }

            if (upstream.Transport == McpTransportKind.StreamableHttp)
            {
                await HandleStreamableHttpAsync(context, upstream, ct).ConfigureAwait(false);
                return;
            }

            if (upstream.Transport == McpTransportKind.LegacySse)
            {
                await HandleLegacySseAsync(context, upstream, ct).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, null, -32600, "Unsupported MCP gateway transport.", ct)
                .ConfigureAwait(false);
        }
        catch (PayloadTooLargeException)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonRpcErrorAsync(context.Response, null, -32600, "Payload exceeds maximum allowed size.", ct)
                    .ConfigureAwait(false);
            }
        }
        catch (HttpRequestException ex)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await WriteJsonRpcErrorAsync(context.Response, null, -32603, SecretRedactor.Redact(ex.Message), ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task HandleViaTunnelAsync(
        HttpContext context,
        McpGatewayUpstream upstream,
        IMcpUpstreamTunnel tunnel,
        CancellationToken ct)
    {
        byte[] requestBytes = [];
        ParsedRpcRequest rpc = new(true, null, null, null);

        if (HttpMethods.IsPost(context.Request.Method))
        {
            requestBytes = await ReadBoundedRequestBytesAsync(context.Request, ct).ConfigureAwait(false);
            rpc = ParseRpcRequest(requestBytes);
            if (!rpc.IsValid)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonRpcErrorAsync(context.Response, null, -32700, "Parse error.", ct).ConfigureAwait(false);
                return;
            }

            if (await TryRejectBlockedToolCallAsync(context.Response, rpc, upstream.ToolFilter, ct).ConfigureAwait(false))
            {
                return;
            }
        }

        // Never copy loopback capability tokens or request paths into McpTunnelRequest.
        string? accept = context.Request.Headers.Accept.ToString();
        McpTunnelRequest tunnelRequest = new()
        {
            ServerName = upstream.Name,
            HttpMethod = context.Request.Method,
            QueryString = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : null,
            ContentType = context.Request.ContentType,
            Accept = string.IsNullOrEmpty(accept) ? null : accept,
            Body = requestBytes,
            ToolFilter = upstream.ToolFilter,
        };

        if (HttpMethods.IsGet(context.Request.Method) || WantsEventStream(tunnelRequest.Accept))
        {
            await WriteTunneledStreamResponseAsync(context.Response, tunnel, tunnelRequest, rpc.IsToolsList, upstream.ToolFilter, ct)
                .ConfigureAwait(false);
            return;
        }

        await WriteTunneledUnaryResponseAsync(context.Response, tunnel, tunnelRequest, rpc.IsToolsList, upstream.ToolFilter, ct)
            .ConfigureAwait(false);
    }

    private async Task WriteTunneledUnaryResponseAsync(
        HttpResponse response,
        IMcpUpstreamTunnel tunnel,
        McpTunnelRequest request,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        McpTunnelResponse tunnelResponse = await tunnel.SendUnaryAsync(request, ct).ConfigureAwait(false);
        if (tunnelResponse.Body.Length > _options.MaxRequestBodyBytes)
        {
            throw new PayloadTooLargeException();
        }

        response.StatusCode = tunnelResponse.StatusCode;
        if (tunnelResponse.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status202Accepted
            || tunnelResponse.Body.IsEmpty)
        {
            return;
        }

        byte[] bodyBytes = tunnelResponse.Body.ToArray();
        string? mediaType = ExtractMediaType(tunnelResponse.ContentType);

        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            response.ContentType = "text/event-stream";
            await RewriteSseBytesAsync(bodyBytes, response, isToolsList, filter, ct).ConfigureAwait(false);
            return;
        }

        bool isSuccess = tunnelResponse.StatusCode is >= 200 and <= 299;
        bool looksLikeJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            || bodyBytes[0] is (byte)'{' or (byte)'[';

        if (looksLikeJson && isSuccess)
        {
            byte[] transformed = TransformJsonPayload(bodyBytes, isToolsList, filter);
            response.ContentType = "application/json";
            await response.Body.WriteAsync(transformed, ct).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(tunnelResponse.ContentType))
        {
            response.ContentType = tunnelResponse.ContentType;
        }

        await response.Body.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
    }

    private async Task WriteTunneledStreamResponseAsync(
        HttpResponse response,
        IMcpUpstreamTunnel tunnel,
        McpTunnelRequest request,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        bool headerWritten = false;
        string? contentType = null;
        long totalBytes = 0;
        ArrayBufferWriter<byte>? filterBuffer = isToolsList && filter is not null ? new ArrayBufferWriter<byte>() : null;

        await foreach (McpTunnelResponse frame in tunnel.SendStreamingAsync(request, ct).ConfigureAwait(false))
        {
            if (!headerWritten)
            {
                response.StatusCode = frame.StatusCode;
                contentType = frame.ContentType;
                if (!string.IsNullOrWhiteSpace(contentType))
                {
                    response.ContentType = contentType;
                }

                headerWritten = true;
            }

            if (frame.Body.IsEmpty)
            {
                continue;
            }

            totalBytes += frame.Body.Length;
            if (totalBytes > _options.MaxRequestBodyBytes)
            {
                throw new PayloadTooLargeException();
            }

            if (filterBuffer is not null)
            {
                filterBuffer.Write(frame.Body.Span);
                continue;
            }

            await response.Body.WriteAsync(frame.Body, ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
        }

        if (filterBuffer is not null && filterBuffer.WrittenCount > 0)
        {
            await WriteFilteredBufferedStreamResponseAsync(response, filterBuffer.WrittenSpan.ToArray(), contentType, filter, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task WriteFilteredBufferedStreamResponseAsync(
        HttpResponse response,
        byte[] bytes,
        string? contentType,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        string? mediaType = ExtractMediaType(contentType);
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await RewriteSseBytesAsync(bytes, response, isToolsList: true, filter, ct).ConfigureAwait(false);
            return;
        }

        byte[] transformed = TransformJsonPayload(bytes, isToolsList: true, filter);
        await response.Body.WriteAsync(transformed, ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task RewriteSseBytesAsync(
        byte[] sseBytes,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        using MemoryStream stream = new(sseBytes, writable: false);
        using BoundedSseStream bounded = new(stream, _options.MaxRequestBodyBytes);
        IAsyncEnumerator<SseItem<string>> enumerator = SseParser.Create(bounded).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                await WriteRewrittenSseItemAsync(response, enumerator.Current, isToolsList, filter, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool WantsEventStream(string? accept) =>
        !string.IsNullOrWhiteSpace(accept)
        && accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        int separator = contentType.IndexOf(';', StringComparison.Ordinal);
        return (separator >= 0 ? contentType[..separator] : contentType).Trim();
    }

    private async Task HandleStreamableHttpAsync(
        HttpContext context,
        McpGatewayUpstream upstream,
        CancellationToken ct)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await ForwardNonPostStreamableAsync(context, upstream, ct).ConfigureAwait(false);
            return;
        }

        byte[] requestBytes = await ReadBoundedRequestBytesAsync(context.Request, ct).ConfigureAwait(false);
        ParsedRpcRequest rpc = ParseRpcRequest(requestBytes);

        if (!rpc.IsValid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, null, -32700, "Parse error.", ct).ConfigureAwait(false);
            return;
        }

        if (await TryRejectBlockedToolCallAsync(context.Response, rpc, upstream.ToolFilter, ct).ConfigureAwait(false))
        {
            return;
        }

        using HttpRequestMessage outbound = BuildJsonPostRequest(upstream.Endpoint, requestBytes);
        ForwardOptionalHeader(context.Request, outbound, "Mcp-Session-Id");
        ForwardOptionalHeader(context.Request, outbound, "MCP-Protocol-Version");
        await ApplyOutboundHeadersAsync(outbound, upstream, ct).ConfigureAwait(false);

        using HttpResponseMessage upstreamResponse = await _httpClient
            .SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        await WriteStreamableResponseAsync(context.Response, upstreamResponse, rpc.IsToolsList, upstream.ToolFilter, ct)
            .ConfigureAwait(false);
    }

    private async Task ForwardNonPostStreamableAsync(
        HttpContext context,
        McpGatewayUpstream upstream,
        CancellationToken ct)
    {
        HttpMethod method = HttpMethods.IsDelete(context.Request.Method) ? HttpMethod.Delete : HttpMethod.Get;
        using HttpRequestMessage outbound = new(method, upstream.Endpoint);
        ForwardOptionalHeader(context.Request, outbound, "Accept");
        ForwardOptionalHeader(context.Request, outbound, "Mcp-Session-Id");
        ForwardOptionalHeader(context.Request, outbound, "MCP-Protocol-Version");
        ForwardOptionalHeader(context.Request, outbound, "Last-Event-ID");
        await ApplyOutboundHeadersAsync(outbound, upstream, ct).ConfigureAwait(false);

        using HttpResponseMessage upstreamResponse = await _httpClient
            .SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        context.Response.StatusCode = (int)upstreamResponse.StatusCode;
        if (upstreamResponse.Content.Headers.ContentType is { } contentType)
        {
            context.Response.ContentType = contentType.ToString();
        }

        if (upstreamResponse.StatusCode is not HttpStatusCode.NoContent and not HttpStatusCode.Accepted)
        {
            using Stream body = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await CopyBoundedStreamAsync(body, context.Response.Body, _options.MaxRequestBodyBytes, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleLegacySseAsync(
        HttpContext context,
        McpGatewayUpstream upstream,
        CancellationToken ct)
    {
        if (HttpMethods.IsDelete(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST, DELETE";
            return;
        }

        byte[] requestBytes = await ReadBoundedRequestBytesAsync(context.Request, ct).ConfigureAwait(false);
        ParsedRpcRequest rpc = ParseRpcRequest(requestBytes);

        if (!rpc.IsValid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, null, -32700, "Parse error.", ct).ConfigureAwait(false);
            return;
        }

        if (await TryRejectBlockedToolCallAsync(context.Response, rpc, upstream.ToolFilter, ct).ConfigureAwait(false))
        {
            return;
        }

        using HttpRequestMessage sseRequest = new(HttpMethod.Get, upstream.Endpoint);
        sseRequest.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        await ApplyOutboundHeadersAsync(sseRequest, upstream, ct).ConfigureAwait(false);

        using HttpResponseMessage sseResponse = await _httpClient
            .SendAsync(sseRequest, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!sseResponse.IsSuccessStatusCode)
        {
            context.Response.StatusCode = (int)sseResponse.StatusCode;
            return;
        }

        await BridgeLegacySseStreamAsync(context.Response, sseResponse, upstream, requestBytes, rpc, ct)
            .ConfigureAwait(false);
    }

    private async Task BridgeLegacySseStreamAsync(
        HttpResponse response,
        HttpResponseMessage sseResponse,
        McpGatewayUpstream upstream,
        byte[] requestBytes,
        ParsedRpcRequest rpc,
        CancellationToken ct)
    {
        using Stream sseStream = await sseResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using BoundedSseStream bounded = new(sseStream, _options.MaxRequestBodyBytes);
        IAsyncEnumerator<SseItem<string>> enumerator = SseParser.Create(bounded).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            Uri? messageEndpoint = await ReadEndpointEventAsync(enumerator, upstream.Endpoint, ct).ConfigureAwait(false);
            if (messageEndpoint is null)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                await WriteJsonRpcErrorAsync(
                    response, rpc.IdRawJson, -32603, "Upstream SSE stream closed before sending an endpoint event.", ct)
                    .ConfigureAwait(false);
                return;
            }

            using HttpRequestMessage postRequest = BuildJsonPostRequest(messageEndpoint, requestBytes);
            await ApplyOutboundHeadersAsync(postRequest, upstream, ct).ConfigureAwait(false);
            using HttpResponseMessage postResponse = await _httpClient
                .SendAsync(postRequest, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!postResponse.IsSuccessStatusCode)
            {
                response.StatusCode = (int)postResponse.StatusCode;
                return;
            }

            if (rpc.IdRawJson is null)
            {
                response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            byte[]? inlinePayload = await TryReadMatchingInlineResponseAsync(postResponse, rpc.IdRawJson, ct)
                .ConfigureAwait(false);
            byte[]? matchedPayload = inlinePayload
                ?? await ReadMatchingSseMessageAsync(enumerator, rpc.IdRawJson, ct).ConfigureAwait(false);

            if (matchedPayload is null)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                await WriteJsonRpcErrorAsync(
                    response, rpc.IdRawJson, -32603, "Upstream SSE stream closed before sending a matching response.", ct)
                    .ConfigureAwait(false);
                return;
            }

            byte[] output = TransformJsonPayload(matchedPayload, rpc.IsToolsList, upstream.ToolFilter);
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/json";
            await response.Body.WriteAsync(output, ct).ConfigureAwait(false);
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ApplyOutboundHeadersAsync(
        HttpRequestMessage request,
        McpGatewayUpstream upstream,
        CancellationToken ct)
    {
        foreach (KeyValuePair<string, string> header in upstream.StaticHeaders)
        {
            request.Headers.Remove(header.Key);
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (_credentialResolver is null || upstream.CredentialHeaders.Count == 0)
        {
            return;
        }

        foreach (KeyValuePair<string, string> mapping in upstream.CredentialHeaders)
        {
            // Secrets are resolved strictly in-memory on outbound requests and never exposed to the model.
            string? secret = await _credentialResolver.ResolveSecretAsync(mapping.Value, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(secret))
            {
                request.Headers.Remove(mapping.Key);
                request.Headers.TryAddWithoutValidation(mapping.Key, secret);
            }
        }
    }

    private async Task WriteStreamableResponseAsync(
        HttpResponse response,
        HttpResponseMessage upstreamResponse,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        response.StatusCode = (int)upstreamResponse.StatusCode;
        if (upstreamResponse.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? sessionIds))
        {
            response.Headers["Mcp-Session-Id"] = sessionIds.ToArray();
        }

        if (upstreamResponse.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Accepted)
        {
            return;
        }

        string? mediaType = upstreamResponse.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            response.ContentType = "text/event-stream";
            await RewriteSseResponseAsync(upstreamResponse, response, isToolsList, filter, ct).ConfigureAwait(false);
            return;
        }

        byte[] bytes = await ReadBoundedContentBytesAsync(upstreamResponse.Content, _options.MaxRequestBodyBytes, ct)
            .ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            return;
        }

        bool looksLikeJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            || bytes[0] is (byte)'{' or (byte)'[';

        if (looksLikeJson && upstreamResponse.IsSuccessStatusCode)
        {
            byte[] transformed = TransformJsonPayload(bytes, isToolsList, filter);
            response.ContentType = "application/json";
            await response.Body.WriteAsync(transformed, ct).ConfigureAwait(false);
            return;
        }

        if (upstreamResponse.Content.Headers.ContentType is { } contentType)
        {
            response.ContentType = contentType.ToString();
        }

        await response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private async Task RewriteSseResponseAsync(
        HttpResponseMessage upstreamResponse,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        using Stream stream = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using BoundedSseStream bounded = new(stream, _options.MaxRequestBodyBytes);
        IAsyncEnumerator<SseItem<string>> enumerator = SseParser.Create(bounded).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                await WriteRewrittenSseItemAsync(response, enumerator.Current, isToolsList, filter, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task WriteRewrittenSseItemAsync(
        HttpResponse response,
        SseItem<string> item,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(item.EventType) &&
            !string.Equals(item.EventType, SseParser.EventTypeDefault, StringComparison.Ordinal))
        {
            await response.WriteAsync($"event: {item.EventType}\n", ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(item.EventId))
        {
            await response.WriteAsync($"id: {item.EventId}\n", ct).ConfigureAwait(false);
        }

        string data = item.Data;
        if (!string.IsNullOrWhiteSpace(data) && (data[0] is '{' or '['))
        {
            byte[] transformed = TransformJsonPayload(Encoding.UTF8.GetBytes(data), isToolsList, filter);
            data = Encoding.UTF8.GetString(transformed);
        }

        await WriteSseDataLinesAsync(response, data, ct).ConfigureAwait(false);
        await response.WriteAsync("\n", ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteSseDataLinesAsync(HttpResponse response, string data, CancellationToken ct)
    {
        int start = 0;
        while (true)
        {
            int newline = data.IndexOf('\n', start);
            if (newline < 0)
            {
                string tail = data[start..];
                if (tail.EndsWith('\r'))
                {
                    tail = tail[..^1];
                }

                await response.WriteAsync($"data: {tail}\n", ct).ConfigureAwait(false);
                return;
            }

            string line = data[start..newline];
            if (line.EndsWith('\r'))
            {
                line = line[..^1];
            }

            await response.WriteAsync($"data: {line}\n", ct).ConfigureAwait(false);
            start = newline + 1;
        }
    }

    private static async Task<bool> TryRejectBlockedToolCallAsync(
        HttpResponse response,
        ParsedRpcRequest rpc,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        if (!IsBlockedToolCall(rpc, filter))
        {
            return false;
        }

        response.StatusCode = StatusCodes.Status200OK;
        string displayName = string.IsNullOrWhiteSpace(rpc.ToolName) ? "<missing>" : rpc.ToolName;
        await WriteJsonRpcErrorAsync(
            response,
            rpc.IdRawJson,
            -32601,
            $"Tool '{displayName}' is not permitted by gateway policy.",
            ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<Uri?> ReadEndpointEventAsync(
        IAsyncEnumerator<SseItem<string>> enumerator,
        Uri baseEndpoint,
        CancellationToken ct)
    {
        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(enumerator.Current.EventType, "endpoint", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string candidate = enumerator.Current.Data.Trim();
            // Require same scheme and authority as baseEndpoint to block cross-origin SSRF redirects.
            if (Uri.TryCreate(baseEndpoint, candidate, out Uri? resolved) &&
                IsAllowedScheme(resolved) &&
                string.Equals(resolved.Authority, baseEndpoint.Authority, StringComparison.OrdinalIgnoreCase))
            {
                return resolved;
            }

            return null;
        }

        return null;
    }

    private async Task<byte[]?> TryReadMatchingInlineResponseAsync(
        HttpResponseMessage postResponse,
        string expectedIdRawJson,
        CancellationToken ct)
    {
        byte[] bytes = await ReadBoundedContentBytesAsync(postResponse.Content, _options.MaxRequestBodyBytes, ct)
            .ConfigureAwait(false);
        if (bytes.Length == 0 || bytes[0] != (byte)'{')
        {
            return null;
        }

        return JsonMatchesId(bytes, expectedIdRawJson) ? bytes : null;
    }

    private static async Task<byte[]?> ReadMatchingSseMessageAsync(
        IAsyncEnumerator<SseItem<string>> enumerator,
        string expectedIdRawJson,
        CancellationToken ct)
    {
        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(enumerator.Current.EventType, SseParser.EventTypeDefault, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] payload = Encoding.UTF8.GetBytes(enumerator.Current.Data);
            if (JsonMatchesId(payload, expectedIdRawJson))
            {
                return payload;
            }
        }

        return null;
    }

    private static async ValueTask<Stream> ConnectValidatedAsync(
        DnsEndPoint endPoint,
        bool allowLoopbackUpstreams,
        CancellationToken ct)
    {
        IPAddress[] addresses = IPAddress.TryParse(endPoint.Host.Trim('[', ']'), out IPAddress? literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endPoint.Host, ct).ConfigureAwait(false);

        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"Upstream host '{endPoint.Host}' did not resolve to any IP address.");
        }

        // Validate every resolved IP before attempting any connection to block dual-record DNS rebinding.
        foreach (IPAddress address in addresses)
        {
            if (IsDisallowedUpstreamIp(address, allowLoopbackUpstreams))
            {
                throw new HttpRequestException($"Upstream host '{endPoint.Host}' resolved to a disallowed IP address.");
            }
        }

        Exception? lastError = null;
        foreach (IPAddress address in addresses)
        {
            IPAddress targetIp = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            Socket socket = new(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(targetIp, endPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException($"Failed to connect to validated upstream '{endPoint.Host}:{endPoint.Port}'.", lastError);
    }

    internal static bool IsDisallowedUpstreamIp(IPAddress address, bool allowLoopbackUpstreams) =>
        SsrfAddressClassifier.IsBlockedAddress(
            address,
            allowLoopback: allowLoopbackUpstreams,
            includeLocalInterfaces: true);

    private Task<byte[]> ReadBoundedRequestBytesAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength.HasValue && request.ContentLength.Value > _options.MaxRequestBodyBytes)
        {
            throw new PayloadTooLargeException();
        }

        return ReadBoundedStreamBytesAsync(request.Body, _options.MaxRequestBodyBytes, ct);
    }

    private static Task<byte[]> ReadBoundedContentBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
        {
            throw new PayloadTooLargeException();
        }

        return ReadBoundedContentStreamAsync(content, maxBytes, ct);
    }

    private static async Task<byte[]> ReadBoundedContentStreamAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadBoundedStreamBytesAsync(stream, maxBytes, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadBoundedStreamBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        try
        {
            ArrayBufferWriter<byte> writer = new();
            long totalRead = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, ReadChunkSize), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return writer.WrittenSpan.ToArray();
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new PayloadTooLargeException();
                }

                writer.Write(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CopyBoundedStreamAsync(Stream source, Stream destination, int maxBytes, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        try
        {
            long totalRead = 0;
            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, ReadChunkSize), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new PayloadTooLargeException();
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsAllowedScheme(Uri uri) =>
        uri.IsAbsoluteUri
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static HttpRequestMessage BuildJsonPostRequest(Uri endpoint, byte[] requestBytes)
    {
        HttpRequestMessage outbound = new(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(requestBytes),
        };
        outbound.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        outbound.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        return outbound;
    }

    private static bool JsonMatchesId(byte[] utf8Json, string expectedIdRawJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("id", out JsonElement idElement))
            {
                return false;
            }

            return string.Equals(idElement.GetRawText(), expectedIdRawJson, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static byte[] TransformJsonPayload(byte[] utf8Json, bool isToolsList, McpGatewayFilter? filter)
    {
        try
        {
            if (isToolsList && filter is not null)
            {
                byte[] filtered = FilterToolsList(utf8Json, filter);
                return DeterministicSchemaWriter.CanonicalizeUtf8(filtered);
            }

            return DeterministicSchemaWriter.CanonicalizeUtf8(utf8Json);
        }
        catch (JsonException)
        {
            return utf8Json;
        }
    }

    private static byte[] FilterToolsList(byte[] utf8Json, McpGatewayFilter filter)
    {
        using JsonDocument doc = JsonDocument.Parse(utf8Json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("result", out JsonElement result) ||
            result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("tools", out JsonElement tools) ||
            tools.ValueKind != JsonValueKind.Array)
        {
            return utf8Json;
        }

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            foreach (JsonProperty rootProp in doc.RootElement.EnumerateObject())
            {
                writer.WritePropertyName(rootProp.Name);
                if (!string.Equals(rootProp.Name, "result", StringComparison.Ordinal))
                {
                    rootProp.Value.WriteTo(writer);
                    continue;
                }

                WriteFilteredResult(writer, result, filter);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteFilteredResult(Utf8JsonWriter writer, JsonElement result, McpGatewayFilter filter)
    {
        writer.WriteStartObject();
        foreach (JsonProperty resultProp in result.EnumerateObject())
        {
            writer.WritePropertyName(resultProp.Name);
            if (!string.Equals(resultProp.Name, "tools", StringComparison.Ordinal))
            {
                resultProp.Value.WriteTo(writer);
                continue;
            }

            writer.WriteStartArray();
            foreach (JsonElement tool in resultProp.Value.EnumerateArray())
            {
                if (tool.ValueKind == JsonValueKind.Object &&
                    tool.TryGetProperty("name", out JsonElement nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String &&
                    nameElement.GetString() is { } toolName &&
                    filter.IsAllowed(toolName))
                {
                    tool.WriteTo(writer);
                }
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static ParsedRpcRequest ParseRpcRequest(byte[] utf8Json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ParsedRpcRequest.Invalid;
            }

            string? idRawJson = doc.RootElement.TryGetProperty("id", out JsonElement idProp)
                ? idProp.GetRawText()
                : null;

            string? method = doc.RootElement.TryGetProperty("method", out JsonElement methodProp) &&
                             methodProp.ValueKind == JsonValueKind.String
                ? methodProp.GetString()
                : null;

            string? toolName = null;
            if (string.Equals(method, "tools/call", StringComparison.Ordinal) &&
                doc.RootElement.TryGetProperty("params", out JsonElement paramsProp) &&
                paramsProp.ValueKind == JsonValueKind.Object &&
                paramsProp.TryGetProperty("name", out JsonElement nameProp) &&
                nameProp.ValueKind == JsonValueKind.String)
            {
                toolName = nameProp.GetString();
            }

            return new ParsedRpcRequest(true, method, idRawJson, toolName);
        }
        catch (JsonException)
        {
            return ParsedRpcRequest.Invalid;
        }
    }

    private static bool IsBlockedToolCall(ParsedRpcRequest rpc, McpGatewayFilter? filter) =>
        filter is not null &&
        string.Equals(rpc.Method, "tools/call", StringComparison.Ordinal) &&
        (string.IsNullOrWhiteSpace(rpc.ToolName) || !filter.IsAllowed(rpc.ToolName));

    private static void ForwardOptionalHeader(HttpRequest incoming, HttpRequestMessage outbound, string headerName)
    {
        if (incoming.Headers.TryGetValue(headerName, out Microsoft.Extensions.Primitives.StringValues values) &&
            values.Count > 0)
        {
            outbound.Headers.TryAddWithoutValidation(headerName, values.ToArray());
        }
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

    internal sealed class PayloadTooLargeException : Exception
    {
        public PayloadTooLargeException()
            : base("HTTP body exceeded maximum allowed byte limit.")
        {
        }
    }

    private sealed class BoundedSseStream(Stream inner, int maxBytes) : Stream
    {
        private long _totalRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            Account(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Account(read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void Account(int read)
        {
            if (read <= 0)
            {
                return;
            }

            _totalRead += read;
            if (_totalRead > maxBytes)
            {
                throw new PayloadTooLargeException();
            }
        }
    }

    private readonly record struct ParsedRpcRequest(
        bool IsValid,
        string? Method,
        string? IdRawJson,
        string? ToolName)
    {
        public static ParsedRpcRequest Invalid => new(false, null, null, null);
        public bool IsToolsList => string.Equals(Method, "tools/list", StringComparison.Ordinal);
    }
}
