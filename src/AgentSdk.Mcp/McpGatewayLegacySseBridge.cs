using System.Buffers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.IO;

namespace AgentSdk.Mcp;

internal static class McpGatewayLegacySseBridge
{
    public static async Task BridgeAsync(
        HttpResponse response,
        HttpResponseMessage sseResponse,
        HttpClient httpClient,
        McpGatewayUpstream upstream,
        RecyclableMemoryStream requestStream,
        ParsedMcpRpcRequest rpc,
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
                RecyclableMemoryStream matchedStream = McpRecyclableStreams.Manager.GetStream("mcp.sse.matched");
                await using (matchedStream.ConfigureAwait(false))
                {
                    LegacySseParserState state = new(matchedStream);
                    SseParser<bool> parser = SseParser.Create(bounded, (eventType, data) =>
                        state.ProcessEvent(eventType, data));

                    IAsyncEnumerator<SseItem<bool>> enumerator = parser.EnumerateAsync(ct).GetAsyncEnumerator(ct);
                    await using (enumerator.ConfigureAwait(false))
                    {
                        await BridgeWithEnumeratorAsync(
                            response,
                            enumerator,
                            state,
                            httpClient,
                            upstream,
                            requestStream,
                            rpc,
                            maxRequestBodyBytes,
                            applyOutboundHeadersAsync,
                            ct).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private static async Task BridgeWithEnumeratorAsync(
        HttpResponse response,
        IAsyncEnumerator<SseItem<bool>> enumerator,
        LegacySseParserState state,
        HttpClient httpClient,
        McpGatewayUpstream upstream,
        RecyclableMemoryStream requestStream,
        ParsedMcpRpcRequest rpc,
        int maxRequestBodyBytes,
        Func<HttpRequestMessage, McpGatewayUpstream, CancellationToken, Task> applyOutboundHeadersAsync,
        CancellationToken ct)
    {
        Uri? messageEndpoint = await ReadEndpointEventAsync(enumerator, state, upstream.Endpoint, ct)
            .ConfigureAwait(false);
        if (messageEndpoint is null)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await McpJsonRpcWriter.WriteErrorAsync(
                response, rpc.IdRawJson, -32603, "Upstream SSE stream closed before sending an endpoint event.", ct)
                .ConfigureAwait(false);
            return;
        }

        using HttpRequestMessage postRequest = McpGateway.BuildJsonPostRequest(messageEndpoint, requestStream);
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

        byte[] expectedIdUtf8 = Encoding.UTF8.GetBytes(rpc.IdRawJson);
        state.ExpectedIdUtf8 = expectedIdUtf8;

        RecyclableMemoryStream? inlineStream = await TryReadMatchingInlineResponseAsync(
            postResponse, expectedIdUtf8, maxRequestBodyBytes, ct).ConfigureAwait(false);
        try
        {
            await WriteMatchedResponseAsync(response, enumerator, state, inlineStream, rpc, upstream.ToolFilter, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            if (inlineStream is not null)
            {
                await inlineStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteMatchedResponseAsync(
        HttpResponse response,
        IAsyncEnumerator<SseItem<bool>> enumerator,
        LegacySseParserState state,
        RecyclableMemoryStream? inlineStream,
        ParsedMcpRpcRequest rpc,
        McpGatewayFilter? filter,
        CancellationToken ct)
    {
        bool matched = inlineStream is not null
            || await ReadMatchingSseMessageAsync(enumerator, ct).ConfigureAwait(false);
        if (!matched)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await McpJsonRpcWriter.WriteErrorAsync(
                response, rpc.IdRawJson, -32603, "Upstream SSE stream closed before sending a matching response.", ct)
                .ConfigureAwait(false);
            return;
        }

        ReadOnlySequence<byte> matchedPayload = (inlineStream ?? state.MatchedStream).GetReadOnlySequence();
        RecyclableMemoryStream transformed = McpRecyclableStreams.Manager.GetStream("mcp.sse.transformed");
        await using (transformed.ConfigureAwait(false))
        {
            ReadOnlySequence<byte> output = McpGateway.TryTransformJsonPayload(
                matchedPayload, rpc.IsToolsList, filter, transformed)
                ? transformed.GetReadOnlySequence()
                : matchedPayload;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/json";
            await McpRecyclableStreams.WriteSequenceAsync(response.Body, output, ct).ConfigureAwait(false);
        }
    }

    private static async Task<Uri?> ReadEndpointEventAsync(
        IAsyncEnumerator<SseItem<bool>> enumerator,
        LegacySseParserState state,
        Uri baseEndpoint,
        CancellationToken ct)
    {
        state.Mode = ParseMode.Endpoint;
        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!enumerator.Current.Data)
            {
                continue;
            }

            string candidate = state.EndpointCandidate?.Trim() ?? string.Empty;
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

    private static async Task<RecyclableMemoryStream?> TryReadMatchingInlineResponseAsync(
        HttpResponseMessage postResponse,
        byte[] expectedIdUtf8,
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        RecyclableMemoryStream stream = await McpGateway.ReadBoundedContentStreamAsync(
            postResponse.Content, maxRequestBodyBytes, "mcp.sse.inline", ct)
            .ConfigureAwait(false);
        ReadOnlySequence<byte> seq = stream.GetReadOnlySequence();
        if (!McpRecyclableStreams.TryGetFirstByte(seq, out byte firstByte) || firstByte != (byte)'{')
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        if (JsonMatchesId(seq, expectedIdUtf8))
        {
            return stream;
        }

        await stream.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    private static async Task<bool> ReadMatchingSseMessageAsync(
        IAsyncEnumerator<SseItem<bool>> enumerator,
        CancellationToken ct)
    {
        while (await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (enumerator.Current.Data)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool JsonMatchesId(ReadOnlySpan<byte> utf8Json, ReadOnlySpan<byte> expectedIdUtf8)
    {
        if (utf8Json.IsEmpty || expectedIdUtf8.IsEmpty)
        {
            return false;
        }

        try
        {
            Utf8JsonReader reader = new(utf8Json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return false;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }

                if (reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    int start = (int)reader.TokenStartIndex;
                    reader.Skip();
                    int end = (int)reader.BytesConsumed;
                    return utf8Json.Slice(start, end - start).SequenceEqual(expectedIdUtf8);
                }

                if (!reader.Read())
                {
                    return false;
                }

                reader.Skip();
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool JsonMatchesId(ReadOnlySequence<byte> utf8Json, ReadOnlySpan<byte> expectedIdUtf8)
    {
        if (utf8Json.IsSingleSegment)
        {
            return JsonMatchesId(utf8Json.FirstSpan, expectedIdUtf8);
        }

        if (utf8Json.IsEmpty || expectedIdUtf8.IsEmpty)
        {
            return false;
        }

        try
        {
            Utf8JsonReader reader = new(utf8Json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }

                bool isId = reader.ValueTextEquals("id"u8);
                if (!reader.Read())
                {
                    return false;
                }

                long start = reader.TokenStartIndex;
                reader.Skip();
                if (isId)
                {
                    long length = reader.BytesConsumed - start;
                    return length == expectedIdUtf8.Length
                        && SequenceMatchesBytes(utf8Json.Slice(start, length), expectedIdUtf8);
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SequenceMatchesBytes(ReadOnlySequence<byte> slice, ReadOnlySpan<byte> expected)
    {
        if (slice.IsSingleSegment)
        {
            return slice.FirstSpan.SequenceEqual(expected);
        }

        int length = expected.Length;
        byte[]? rented = length > 256 ? ArrayPool<byte>.Shared.Rent(length) : null;
        try
        {
            Span<byte> scratch = rented is null
                ? stackalloc byte[256]
                : rented.AsSpan(0, length);
            Span<byte> target = scratch[..length];
            slice.CopyTo(target);
            return target.SequenceEqual(expected);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private enum ParseMode
    {
        Endpoint,
        Response,
    }

    private sealed class LegacySseParserState(RecyclableMemoryStream matchedStream)
    {
        public RecyclableMemoryStream MatchedStream { get; } = matchedStream;
        public ParseMode Mode { get; set; } = ParseMode.Endpoint;
        public string? EndpointCandidate { get; private set; }
        public byte[]? ExpectedIdUtf8
        {
            get => _expectedIdUtf8;
            set
            {
                _expectedIdUtf8 = value;
                Mode = ParseMode.Response;
            }
        }

        private byte[]? _expectedIdUtf8;

        public bool ProcessEvent(string eventType, ReadOnlySpan<byte> data)
        {
            if (Mode == ParseMode.Endpoint)
            {
                if (string.Equals(eventType, "endpoint", StringComparison.OrdinalIgnoreCase))
                {
                    EndpointCandidate = Encoding.UTF8.GetString(data);
                    return true;
                }

                return false;
            }

            if (!string.Equals(eventType, SseParser.EventTypeDefault, StringComparison.OrdinalIgnoreCase)
                || _expectedIdUtf8 is null)
            {
                return false;
            }

            if (!JsonMatchesId(data, _expectedIdUtf8))
            {
                return false;
            }

            MatchedStream.Position = 0;
            MatchedStream.SetLength(0);
            MatchedStream.Write(data);
            return true;
        }
    }
}
