using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;
using Microsoft.AspNetCore.Http;

namespace AgentSdk.Mcp;

/// <summary>
/// Loopback HTTP gateway proxy that forwards MCP traffic to upstream Streamable HTTP or Legacy SSE servers,
/// injecting credentials strictly in-memory, enforcing tool filters, and emitting deterministically sorted JSON.
/// </summary>
/// <remarks>
/// <para>
/// <b>In-memory credential injection:</b> secret headers configured in <see cref="McpGatewayUpstream.CredentialHeaders"/>
/// are resolved via <see cref="ICredentialResolver"/> solely when constructing outbound HTTP requests;
/// secret values are never written to disk configs or exposed to the model/agent process.
/// </para>
/// <para>
/// <b>SSE-to-HTTP bridging:</b> for <see cref="McpTransportKind.LegacySse"/> upstreams, each POST opens
/// a GET SSE stream, validates that the announced <c>endpoint</c> event shares the upstream authority
/// (preventing cross-origin SSRF redirects), posts the JSON-RPC body, and returns the matching response
/// as a single <c>application/json</c> payload.
/// </para>
/// <para>
/// <b>Tool-filter enforcement:</b> when <see cref="McpGatewayUpstream.ToolFilter"/> is present,
/// disallowed <c>tools/call</c> requests are rejected locally with JSON-RPC <c>-32601</c> and
/// <c>tools/list</c> responses strip disallowed entries prior to canonical sorting.
/// </para>
/// </remarks>
public sealed class McpGateway
{
    private readonly HttpClient _httpClient;
    private readonly ICredentialResolver? _credentialResolver;

    /// <summary>
    /// Initializes a new <see cref="McpGateway"/>.
    /// </summary>
    /// <param name="httpClient">HTTP client used for outbound upstream requests.</param>
    /// <param name="credentialResolver">Optional credential resolver for injecting secret headers in-memory.</param>
    public McpGateway(HttpClient httpClient, ICredentialResolver? credentialResolver = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _credentialResolver = credentialResolver;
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
        await WriteJsonRpcErrorAsync(
            context.Response,
            idRawJson: null,
            code: -32600,
            message: "Unsupported MCP gateway transport.",
            ct).ConfigureAwait(false);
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

        byte[] requestBytes = await ReadRequestBytesAsync(context.Request.Body, ct).ConfigureAwait(false);
        ParsedRpcRequest rpc = ParseRpcRequest(requestBytes);

        if (!rpc.IsValid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, idRawJson: null, -32700, "Parse error.", ct)
                .ConfigureAwait(false);
            return;
        }

        if (IsBlockedToolCall(rpc, upstream.ToolFilter))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            await WriteJsonRpcErrorAsync(
                context.Response,
                rpc.IdRawJson,
                -32601,
                $"Tool '{rpc.ToolName}' is not permitted by gateway policy.",
                ct).ConfigureAwait(false);
            return;
        }

        using HttpRequestMessage outbound = new(HttpMethod.Post, upstream.Endpoint);
        outbound.Content = new ByteArrayContent(requestBytes);
        outbound.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        outbound.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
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
            await body.CopyToAsync(context.Response.Body, ct).ConfigureAwait(false);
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

        byte[] requestBytes = await ReadRequestBytesAsync(context.Request.Body, ct).ConfigureAwait(false);
        ParsedRpcRequest rpc = ParseRpcRequest(requestBytes);

        if (!rpc.IsValid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcErrorAsync(context.Response, idRawJson: null, -32700, "Parse error.", ct)
                .ConfigureAwait(false);
            return;
        }

        if (IsBlockedToolCall(rpc, upstream.ToolFilter))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            await WriteJsonRpcErrorAsync(
                context.Response,
                rpc.IdRawJson,
                -32601,
                $"Tool '{rpc.ToolName}' is not permitted by gateway policy.",
                ct).ConfigureAwait(false);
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
        using StreamReader reader = new(sseStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        Uri? messageEndpoint = await ReadEndpointEventAsync(reader, upstream.Endpoint, ct).ConfigureAwait(false);
        if (messageEndpoint is null)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await WriteJsonRpcErrorAsync(
                response,
                rpc.IdRawJson,
                -32603,
                "Upstream SSE stream closed before sending an endpoint event.",
                ct).ConfigureAwait(false);
            return;
        }

        using HttpResponseMessage postResponse = await PostLegacySseMessageAsync(messageEndpoint, requestBytes, upstream, ct)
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
            ?? await ReadMatchingSseMessageAsync(reader, rpc.IdRawJson, ct).ConfigureAwait(false);

        if (matchedPayload is null)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await WriteJsonRpcErrorAsync(
                response,
                rpc.IdRawJson,
                -32603,
                "Upstream SSE stream closed before sending a matching response.",
                ct).ConfigureAwait(false);
            return;
        }

        byte[] output = TransformJsonPayload(matchedPayload, rpc.IsToolsList, upstream.ToolFilter);
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.Body.WriteAsync(output, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> PostLegacySseMessageAsync(
        Uri messageEndpoint,
        byte[] requestBytes,
        McpGatewayUpstream upstream,
        CancellationToken ct)
    {
        using HttpRequestMessage postRequest = new(HttpMethod.Post, messageEndpoint);
        postRequest.Content = new ByteArrayContent(requestBytes);
        postRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        postRequest.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        await ApplyOutboundHeadersAsync(postRequest, upstream, ct).ConfigureAwait(false);

        return await _httpClient.SendAsync(postRequest, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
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

    private static async Task WriteStreamableResponseAsync(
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

        byte[] bytes = await upstreamResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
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

    private static async Task RewriteSseResponseAsync(
        HttpResponseMessage upstreamResponse,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        using Stream stream = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        while (await ReadSseEventAsync(reader, ct).ConfigureAwait(false) is { } sseEvent)
        {
            if (!string.IsNullOrEmpty(sseEvent.EventName))
            {
                await response.WriteAsync($"event: {sseEvent.EventName}\n", ct).ConfigureAwait(false);
            }

            string data = sseEvent.Data;
            if (!string.IsNullOrWhiteSpace(data) && (data[0] is '{' or '['))
            {
                byte[] transformed = TransformJsonPayload(Encoding.UTF8.GetBytes(data), isToolsList, filter);
                data = Encoding.UTF8.GetString(transformed);
            }

            await response.WriteAsync($"data: {data}\n\n", ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<Uri?> ReadEndpointEventAsync(
        StreamReader reader,
        Uri baseEndpoint,
        CancellationToken ct)
    {
        while (await ReadSseEventAsync(reader, ct).ConfigureAwait(false) is { } sseEvent)
        {
            if (!string.Equals(sseEvent.EventName, "endpoint", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string candidate = sseEvent.Data.Trim();
            // Require same scheme and authority as baseEndpoint to block cross-origin SSRF redirects.
            if (Uri.TryCreate(baseEndpoint, candidate, out Uri? resolved) &&
                (string.Equals(resolved.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(resolved.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(resolved.Authority, baseEndpoint.Authority, StringComparison.OrdinalIgnoreCase))
            {
                return resolved;
            }

            return null;
        }

        return null;
    }

    private static async Task<byte[]?> TryReadMatchingInlineResponseAsync(
        HttpResponseMessage postResponse,
        string expectedIdRawJson,
        CancellationToken ct)
    {
        byte[] bytes = await postResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length == 0 || bytes[0] != (byte)'{')
        {
            return null;
        }

        return JsonMatchesId(bytes, expectedIdRawJson) ? bytes : null;
    }

    private static async Task<byte[]?> ReadMatchingSseMessageAsync(
        StreamReader reader,
        string expectedIdRawJson,
        CancellationToken ct)
    {
        while (await ReadSseEventAsync(reader, ct).ConfigureAwait(false) is { } sseEvent)
        {
            if (sseEvent.EventName.Length > 0 &&
                !string.Equals(sseEvent.EventName, "message", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] payload = Encoding.UTF8.GetBytes(sseEvent.Data);
            if (JsonMatchesId(payload, expectedIdRawJson))
            {
                return payload;
            }
        }

        return null;
    }

    private static async Task<SseEvent?> ReadSseEventAsync(StreamReader reader, CancellationToken ct)
    {
        string eventName = string.Empty;
        StringBuilder? dataBuilder = null;

        while (true)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return dataBuilder is null ? null : new SseEvent(eventName, dataBuilder.ToString());
            }

            if (line.Length == 0)
            {
                if (dataBuilder is not null)
                {
                    return new SseEvent(eventName, dataBuilder.ToString());
                }

                eventName = string.Empty;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            int colonIndex = line.IndexOf(':', StringComparison.Ordinal);
            if (colonIndex < 0)
            {
                continue;
            }

            string field = line[..colonIndex];
            string value = colonIndex + 1 < line.Length && line[colonIndex + 1] == ' '
                ? line[(colonIndex + 2)..]
                : line[(colonIndex + 1)..];

            if (string.Equals(field, "event", StringComparison.Ordinal))
            {
                eventName = value;
            }
            else if (string.Equals(field, "data", StringComparison.Ordinal))
            {
                dataBuilder ??= new StringBuilder();
                if (dataBuilder.Length > 0)
                {
                    dataBuilder.Append('\n');
                }

                dataBuilder.Append(value);
            }
        }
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
        rpc.ToolName is not null &&
        !filter.IsAllowed(rpc.ToolName);

    private static void ForwardOptionalHeader(HttpRequest incoming, HttpRequestMessage outbound, string headerName)
    {
        if (incoming.Headers.TryGetValue(headerName, out Microsoft.Extensions.Primitives.StringValues values) &&
            values.Count > 0)
        {
            outbound.Headers.TryAddWithoutValidation(headerName, values.ToArray());
        }
    }

    private static async Task<byte[]> ReadRequestBytesAsync(Stream body, CancellationToken ct)
    {
        using MemoryStream ms = new();
        await body.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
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

    private readonly record struct ParsedRpcRequest(
        bool IsValid,
        string? Method,
        string? IdRawJson,
        string? ToolName)
    {
        public static ParsedRpcRequest Invalid => new(false, null, null, null);
        public bool IsToolsList => string.Equals(Method, "tools/list", StringComparison.Ordinal);
    }

    private readonly record struct SseEvent(string EventName, string Data);
}
