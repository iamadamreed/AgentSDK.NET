using System.Buffers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AgentSdk.Mcp;

internal static class McpGatewayLegacySseBridge
{
    public static async Task BridgeAsync(
        HttpResponse response,
        HttpResponseMessage sseResponse,
        HttpClient httpClient,
        McpGatewayUpstream upstream,
        byte[] requestBytes,
        McpGateway.ParsedRpcRequest rpc,
        int maxRequestBodyBytes,
        Func<HttpRequestMessage, McpGatewayUpstream, CancellationToken, Task> applyOutboundHeadersAsync,
        CancellationToken ct)
    {
        Stream sseStream = await sseResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (sseStream.ConfigureAwait(false))
        {
            McpGateway.BoundedSseStream bounded = new(sseStream, maxRequestBodyBytes);
            await using (bounded.ConfigureAwait(false))
            {
                IAsyncEnumerator<SseItem<string>> enumerator =
                    SseParser.Create(bounded).EnumerateAsync(ct).GetAsyncEnumerator(ct);
                await using (enumerator.ConfigureAwait(false))
                {
                    await BridgeWithEnumeratorAsync(
                        response,
                        enumerator,
                        httpClient,
                        upstream,
                        requestBytes,
                        rpc,
                        maxRequestBodyBytes,
                        applyOutboundHeadersAsync,
                        ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task BridgeWithEnumeratorAsync(
        HttpResponse response,
        IAsyncEnumerator<SseItem<string>> enumerator,
        HttpClient httpClient,
        McpGatewayUpstream upstream,
        byte[] requestBytes,
        McpGateway.ParsedRpcRequest rpc,
        int maxRequestBodyBytes,
        Func<HttpRequestMessage, McpGatewayUpstream, CancellationToken, Task> applyOutboundHeadersAsync,
        CancellationToken ct)
    {
        Uri? messageEndpoint = await ReadEndpointEventAsync(enumerator, upstream.Endpoint, ct).ConfigureAwait(false);
        if (messageEndpoint is null)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await McpJsonRpcWriter.WriteErrorAsync(
                response, rpc.IdRawJson, -32603, "Upstream SSE stream closed before sending an endpoint event.", ct)
                .ConfigureAwait(false);
            return;
        }

        using HttpRequestMessage postRequest = McpGateway.BuildJsonPostRequest(messageEndpoint, requestBytes);
        await applyOutboundHeadersAsync(postRequest, upstream, ct).ConfigureAwait(false);
        using HttpResponseMessage postResponse = await httpClient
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

        byte[]? inlinePayload = await TryReadMatchingInlineResponseAsync(postResponse, rpc.IdRawJson, maxRequestBodyBytes, ct)
            .ConfigureAwait(false);
        byte[]? matchedPayload = inlinePayload
            ?? await ReadMatchingSseMessageAsync(enumerator, rpc.IdRawJson, ct).ConfigureAwait(false);

        if (matchedPayload is null)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await McpJsonRpcWriter.WriteErrorAsync(
                response, rpc.IdRawJson, -32603, "Upstream SSE stream closed before sending a matching response.", ct)
                .ConfigureAwait(false);
            return;
        }

        ArrayBufferWriter<byte> transformed = new(matchedPayload.Length);
        ReadOnlyMemory<byte> output = McpGateway.TryTransformJsonPayload(matchedPayload, rpc.IsToolsList, upstream.ToolFilter, transformed)
            ? transformed.WrittenMemory
            : matchedPayload;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.Body.WriteAsync(output, ct).ConfigureAwait(false);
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
            if (Uri.TryCreate(baseEndpoint, candidate, out Uri? resolved)
                && McpGateway.IsAllowedScheme(resolved)
                && string.Equals(resolved.Authority, baseEndpoint.Authority, StringComparison.OrdinalIgnoreCase))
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
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        byte[] bytes = await McpGateway.ReadBoundedContentBytesAsync(postResponse.Content, maxRequestBodyBytes, ct)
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

    private static bool JsonMatchesId(byte[] utf8Json, string expectedIdRawJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("id"u8, out JsonElement idElement))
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
}
