using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.IO;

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
            await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32600, "Upstream endpoint scheme must be http or https.", ct)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            if (_upstreamTunnel is not null)
            {
                await McpGatewayTunnelHandler.HandleAsync(context, upstream, _upstreamTunnel, _options.MaxRequestBodyBytes, ct)
                    .ConfigureAwait(false);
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
            await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32600, "Unsupported MCP gateway transport.", ct)
                .ConfigureAwait(false);
        }
        catch (PayloadTooLargeException)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32600, "Payload exceeds maximum allowed size.", ct)
                    .ConfigureAwait(false);
            }
        }
        catch (HttpRequestException ex)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32603, SecretRedactor.Redact(ex.Message), ct)
                    .ConfigureAwait(false);
            }
        }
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

        if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > _options.MaxRequestBodyBytes)
        {
            throw new PayloadTooLargeException();
        }

        RecyclableMemoryStream requestStream = await ReadBoundedStreamAsync(
            context.Request.Body, _options.MaxRequestBodyBytes, "mcp.gateway.request", ct)
            .ConfigureAwait(false);
        await using (requestStream.ConfigureAwait(false))
        {
            ReadOnlySequence<byte> requestSeq = requestStream.GetReadOnlySequence();
            ParsedMcpRpcRequest rpc = ParseRpcRequest(requestSeq);

            if (!rpc.IsValid)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32700, "Parse error.", ct).ConfigureAwait(false);
                return;
            }

            if (await TryRejectBlockedToolCallAsync(context.Response, rpc, upstream.ToolFilter, ct).ConfigureAwait(false))
            {
                return;
            }

            using HttpRequestMessage outbound = BuildJsonPostRequest(upstream.Endpoint, requestStream);
            ForwardOptionalHeader(context.Request, outbound, "Mcp-Session-Id");
            ForwardOptionalHeader(context.Request, outbound, "MCP-Protocol-Version");
            await ApplyOutboundHeadersAsync(outbound, upstream, ct).ConfigureAwait(false);

            using HttpResponseMessage upstreamResponse = await _httpClient
                .SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            await WriteStreamableResponseAsync(context.Response, upstreamResponse, rpc.IsToolsList, upstream.ToolFilter, ct)
                .ConfigureAwait(false);
        }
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
            Stream body = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                await CopyBoundedStreamAsync(body, context.Response.Body, _options.MaxRequestBodyBytes, ct).ConfigureAwait(false);
            }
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

        if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > _options.MaxRequestBodyBytes)
        {
            throw new PayloadTooLargeException();
        }

        RecyclableMemoryStream requestStream = await ReadBoundedStreamAsync(
            context.Request.Body, _options.MaxRequestBodyBytes, "mcp.gateway.sse_request", ct)
            .ConfigureAwait(false);
        await using (requestStream.ConfigureAwait(false))
        {
            await HandleLegacySseRequestAsync(context, upstream, requestStream, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleLegacySseRequestAsync(
        HttpContext context,
        McpGatewayUpstream upstream,
        RecyclableMemoryStream requestStream,
        CancellationToken ct)
    {
        ParsedMcpRpcRequest rpc = ParseRpcRequest(requestStream.GetReadOnlySequence());

        if (!rpc.IsValid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32700, "Parse error.", ct).ConfigureAwait(false);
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

        await McpGatewayLegacySseBridge.BridgeAsync(
            context.Response,
            sseResponse,
            _httpClient,
            upstream,
            requestStream,
            rpc,
            _options.MaxRequestBodyBytes,
            ApplyOutboundHeadersAsync,
            ct).ConfigureAwait(false);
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
        if (upstreamResponse.Headers.NonValidated.TryGetValues("Mcp-Session-Id", out HeaderStringValues sessionIds)
            && sessionIds.Count > 0)
        {
            response.Headers["Mcp-Session-Id"] = sessionIds.Count == 1
                ? new StringValues(sessionIds.ToString())
                : new StringValues(sessionIds.ToArray());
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

        RecyclableMemoryStream rawBuffer = await ReadBoundedContentStreamAsync(
            upstreamResponse.Content,
            _options.MaxRequestBodyBytes,
            "mcp.gateway.response",
            ct).ConfigureAwait(false);
        await using (rawBuffer.ConfigureAwait(false))
        {
            await WriteBufferedStreamableResponseAsync(
                response, upstreamResponse, rawBuffer, mediaType, isToolsList, filter, ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteBufferedStreamableResponseAsync(
        HttpResponse response,
        HttpResponseMessage upstreamResponse,
        RecyclableMemoryStream rawBuffer,
        string? mediaType,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        if (rawBuffer.Length == 0)
        {
            return;
        }

        ReadOnlySequence<byte> raw = rawBuffer.GetReadOnlySequence();
        bool looksLikeJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            || (McpRecyclableStreams.TryGetFirstByte(raw, out byte firstByte) && firstByte is (byte)'{' or (byte)'[');

        if (looksLikeJson && upstreamResponse.IsSuccessStatusCode)
        {
            RecyclableMemoryStream transformed = McpRecyclableStreams.Manager.GetStream("mcp.gateway.transformed");
            await using (transformed.ConfigureAwait(false))
            {
                ReadOnlySequence<byte> output = TryTransformJsonPayload(raw, isToolsList, filter, transformed)
                    ? transformed.GetReadOnlySequence()
                    : raw;
                response.ContentType = "application/json";
                await McpRecyclableStreams.WriteSequenceAsync(response.Body, output, ct).ConfigureAwait(false);
                return;
            }
        }

        if (upstreamResponse.Content.Headers.ContentType is { } contentType)
        {
            response.ContentType = contentType.ToString();
        }

        await McpRecyclableStreams.WriteSequenceAsync(response.Body, raw, ct).ConfigureAwait(false);
    }

    private async Task RewriteSseResponseAsync(
        HttpResponseMessage upstreamResponse,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        Stream stream = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            BoundedSseStream bounded = new(stream, _options.MaxRequestBodyBytes);
            await using (bounded.ConfigureAwait(false))
            {
                await RewriteSseStreamAsync(bounded, response, isToolsList, filter, ct).ConfigureAwait(false);
            }
        }
    }

    internal static async Task RewriteSseStreamAsync(
        Stream bounded,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        RecyclableMemoryStream dataScratch = McpRecyclableStreams.Manager.GetStream("mcp.sse.data");
        await using (dataScratch.ConfigureAwait(false))
        {
            RecyclableMemoryStream itemBuffer = McpRecyclableStreams.Manager.GetStream("mcp.sse.item");
            await using (itemBuffer.ConfigureAwait(false))
            {
                SseParser<bool> parser = SseParser.Create(bounded, (_, data) =>
                {
                    dataScratch.Position = 0;
                    dataScratch.SetLength(0);
                    ReadOnlySpan<byte> trimmed = data.TrimStart(" \t\r\n"u8);
                    if (!trimmed.IsEmpty
                        && trimmed[0] is (byte)'{' or (byte)'['
                        && TryTransformJsonPayload(trimmed, isToolsList, filter, dataScratch))
                    {
                        return true;
                    }

                    dataScratch.Write(data);
                    return false;
                });

                IAsyncEnumerator<SseItem<bool>> enumerator = parser.EnumerateAsync(ct).GetAsyncEnumerator(ct);
                await using (enumerator.ConfigureAwait(false))
                {
                    while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        itemBuffer.Position = 0;
                        itemBuffer.SetLength(0);
                        McpJsonRpcWriter.AppendSseItemUtf8(
                            itemBuffer,
                            enumerator.Current.EventType,
                            enumerator.Current.EventId,
                            dataScratch.GetReadOnlySequence());
                        await McpRecyclableStreams.WriteSequenceAsync(
                            response.Body, itemBuffer.GetReadOnlySequence(), ct).ConfigureAwait(false);
                        await response.Body.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    internal static async Task<bool> TryRejectBlockedToolCallAsync(
        HttpResponse response,
        ParsedMcpRpcRequest rpc,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        if (!IsBlockedToolCall(rpc, filter))
        {
            return false;
        }

        response.StatusCode = StatusCodes.Status200OK;
        string displayName = string.IsNullOrWhiteSpace(rpc.ToolName) ? "<missing>" : rpc.ToolName;
        await McpJsonRpcWriter.WriteErrorAsync(
            response,
            rpc.IdRawJson,
            -32601,
            $"Tool '{displayName}' is not permitted by gateway policy.",
            ct).ConfigureAwait(false);
        return true;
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

    internal static Task<byte[]> ReadBoundedRequestBytesAsync(HttpRequest request, int maxBytes, CancellationToken ct)
    {
        if (request.ContentLength.HasValue && request.ContentLength.Value > maxBytes)
        {
            throw new PayloadTooLargeException();
        }

        return ReadBoundedStreamBytesAsync(request.Body, maxBytes, ct);
    }

    internal static async Task<byte[]> ReadBoundedContentBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        RecyclableMemoryStream rms = await ReadBoundedContentStreamAsync(content, maxBytes, "mcp.read-bytes", ct)
            .ConfigureAwait(false);
        await using (rms.ConfigureAwait(false))
        {
            return CopySequenceToArray(rms.GetReadOnlySequence());
        }
    }

    internal static async Task<RecyclableMemoryStream> ReadBoundedContentStreamAsync(
        HttpContent content,
        int maxBytes,
        string tag,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
        {
            throw new PayloadTooLargeException();
        }

        Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            return await ReadBoundedStreamAsync(stream, maxBytes, tag, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<byte[]> ReadBoundedStreamBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        RecyclableMemoryStream rms = await ReadBoundedStreamAsync(stream, maxBytes, "mcp.read-bytes", ct)
            .ConfigureAwait(false);
        await using (rms.ConfigureAwait(false))
        {
            return CopySequenceToArray(rms.GetReadOnlySequence());
        }
    }

    internal static async Task<RecyclableMemoryStream> ReadBoundedStreamAsync(
        Stream stream,
        int maxBytes,
        string tag,
        CancellationToken ct)
    {
        RecyclableMemoryStream result = McpRecyclableStreams.Manager.GetStream(tag);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        try
        {
            long totalRead = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, ReadChunkSize), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    result.Position = 0;
                    return result;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new PayloadTooLargeException();
                }

                result.Write(buffer.AsSpan(0, read));
            }
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte[] CopySequenceToArray(ReadOnlySequence<byte> sequence)
    {
        if (sequence.IsEmpty)
        {
            return [];
        }

        byte[] result = new byte[sequence.Length];
        sequence.CopyTo(result);
        return result;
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

    internal static bool IsAllowedScheme(Uri uri) =>
        uri.IsAbsoluteUri
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    internal static HttpRequestMessage BuildJsonPostRequest(Uri endpoint, RecyclableMemoryStream requestStream)
    {
        HttpRequestMessage outbound = new(HttpMethod.Post, endpoint)
        {
            Content = new McpRecyclableStreams.RecyclableStreamHttpContent(requestStream, ownsStream: false),
        };
        outbound.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        outbound.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        return outbound;
    }

    internal static bool TryTransformJsonPayload(
        ReadOnlySpan<byte> utf8Json,
        bool isToolsList,
        McpGatewayFilter? filter,
        IBufferWriter<byte> destination)
    {
        try
        {
            Func<string, bool>? toolFilter = isToolsList && filter is not null ? filter.IsAllowed : null;
            DeterministicSchemaWriter.WriteCanonicalUtf8(utf8Json, destination, toolFilter);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryTransformJsonPayload(
        ReadOnlyMemory<byte> utf8Json,
        bool isToolsList,
        McpGatewayFilter? filter,
        IBufferWriter<byte> destination) =>
        TryTransformJsonPayload(new ReadOnlySequence<byte>(utf8Json), isToolsList, filter, destination);

    internal static bool TryTransformJsonPayload(
        ReadOnlySequence<byte> utf8Json,
        bool isToolsList,
        McpGatewayFilter? filter,
        IBufferWriter<byte> destination)
    {
        try
        {
            Func<string, bool>? toolFilter = isToolsList && filter is not null ? filter.IsAllowed : null;
            DeterministicSchemaWriter.WriteCanonicalUtf8(utf8Json, destination, toolFilter);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static ParsedMcpRpcRequest ParseRpcRequest(byte[] utf8Json) =>
        McpJsonRpcHeaderScanner.ParseRequest(utf8Json);

    internal static ParsedMcpRpcRequest ParseRpcRequest(ReadOnlySequence<byte> utf8Json) =>
        McpJsonRpcHeaderScanner.ParseRequest(utf8Json);

    private static bool IsBlockedToolCall(ParsedMcpRpcRequest rpc, McpGatewayFilter? filter) =>
        filter is not null
        && string.Equals(rpc.Method, "tools/call", StringComparison.Ordinal)
        && (string.IsNullOrWhiteSpace(rpc.ToolName) || !filter.IsAllowed(rpc.ToolName));

    private static void ForwardOptionalHeader(HttpRequest incoming, HttpRequestMessage outbound, string headerName)
    {
        if (incoming.Headers.TryGetValue(headerName, out StringValues values) && values.Count > 0)
        {
            if (values.Count == 1)
            {
                outbound.Headers.TryAddWithoutValidation(headerName, values[0]);
            }
            else
            {
                outbound.Headers.TryAddWithoutValidation(headerName, (IEnumerable<string?>)values);
            }
        }
    }

    internal sealed class PayloadTooLargeException : Exception
    {
        public PayloadTooLargeException()
            : base("HTTP body exceeded maximum allowed byte limit.")
        {
        }
    }

    internal sealed class BoundedSseStream(Stream inner, int maxBytes) : Stream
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
}
