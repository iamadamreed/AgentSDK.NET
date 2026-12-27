using System.Buffers;
using Microsoft.AspNetCore.Http;
using Microsoft.IO;

namespace AgentSdk.Mcp;

internal static class McpGatewayTunnelHandler
{
    public static async Task HandleAsync(
        HttpContext context,
        McpGatewayUpstream upstream,
        IMcpUpstreamTunnel tunnel,
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        byte[] requestBytes = [];
        ParsedMcpRpcRequest rpc = ParsedMcpRpcRequest.NonPost;

        if (HttpMethods.IsPost(context.Request.Method))
        {
            requestBytes = await McpGateway.ReadBoundedRequestBytesAsync(context.Request, maxRequestBodyBytes, ct)
                .ConfigureAwait(false);
            rpc = McpGateway.ParseRpcRequest(requestBytes);
            if (!rpc.IsValid)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await McpJsonRpcWriter.WriteErrorAsync(context.Response, null, -32700, "Parse error.", ct)
                    .ConfigureAwait(false);
                return;
            }

            if (await McpGateway.TryRejectBlockedToolCallAsync(context.Response, rpc, upstream.ToolFilter, ct)
                    .ConfigureAwait(false))
            {
                return;
            }
        }

        // Never copy loopback capability tokens or request paths into McpTunnelRequest.
        string accept = context.Request.Headers.Accept.ToString();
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
            await WriteTunneledStreamResponseAsync(context.Response, tunnel, tunnelRequest, rpc.IsToolsList, upstream.ToolFilter, maxRequestBodyBytes, ct)
                .ConfigureAwait(false);
            return;
        }

        await WriteTunneledUnaryResponseAsync(context.Response, tunnel, tunnelRequest, rpc.IsToolsList, upstream.ToolFilter, maxRequestBodyBytes, ct)
            .ConfigureAwait(false);
    }

    private static async Task WriteTunneledUnaryResponseAsync(
        HttpResponse response,
        IMcpUpstreamTunnel tunnel,
        McpTunnelRequest request,
        bool isToolsList,
        McpGatewayFilter? filter,
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        McpTunnelResponse tunnelResponse = await tunnel.SendUnaryAsync(request, ct).ConfigureAwait(false);
        if (tunnelResponse.Body.Length > maxRequestBodyBytes)
        {
            throw new McpGateway.PayloadTooLargeException();
        }

        response.StatusCode = tunnelResponse.StatusCode;
        if (tunnelResponse.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status202Accepted
            || tunnelResponse.Body.IsEmpty)
        {
            return;
        }

        ReadOnlyMemory<byte> body = tunnelResponse.Body;
        string? mediaType = ExtractMediaType(tunnelResponse.ContentType);

        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            response.ContentType = "text/event-stream";
            await RewriteSseMemoryAsync(body, response, isToolsList, filter, maxRequestBodyBytes, ct)
                .ConfigureAwait(false);
            return;
        }

        bool isSuccess = tunnelResponse.StatusCode is >= 200 and <= 299;
        bool looksLikeJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            || body.Span[0] is (byte)'{' or (byte)'[';

        if (looksLikeJson && isSuccess)
        {
            RecyclableMemoryStream transformed = McpRecyclableStreams.Manager.GetStream("mcp.tunnel.transformed");
            await using (transformed.ConfigureAwait(false))
            {
                if (McpGateway.TryTransformJsonPayload(body, isToolsList, filter, transformed))
                {
                    response.ContentType = "application/json";
                    await McpRecyclableStreams.WriteSequenceAsync(
                        response.Body, transformed.GetReadOnlySequence(), ct).ConfigureAwait(false);
                    return;
                }
            }

            response.ContentType = "application/json";
            await response.Body.WriteAsync(body, ct).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(tunnelResponse.ContentType))
        {
            response.ContentType = tunnelResponse.ContentType;
        }

        await response.Body.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static async Task WriteTunneledStreamResponseAsync(
        HttpResponse response,
        IMcpUpstreamTunnel tunnel,
        McpTunnelRequest request,
        bool isToolsList,
        McpGatewayFilter? filter,
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        bool headerWritten = false;
        string? contentType = null;
        long totalBytes = 0;
        RecyclableMemoryStream? filterBuffer = isToolsList && filter is not null
            ? McpRecyclableStreams.Manager.GetStream("mcp.tunnel.filter")
            : null;
        try
        {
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
                if (totalBytes > maxRequestBodyBytes)
                {
                    throw new McpGateway.PayloadTooLargeException();
                }

                if (filterBuffer is not null)
                {
                    filterBuffer.Write(frame.Body.Span);
                    continue;
                }

                await response.Body.WriteAsync(frame.Body, ct).ConfigureAwait(false);
                await response.Body.FlushAsync(ct).ConfigureAwait(false);
            }

            if (filterBuffer is not null && filterBuffer.Length > 0)
            {
                await WriteFilteredBufferedStreamResponseAsync(
                    response, filterBuffer.GetReadOnlySequence(), contentType, filter, maxRequestBodyBytes, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (filterBuffer is not null)
            {
                await filterBuffer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteFilteredBufferedStreamResponseAsync(
        HttpResponse response,
        ReadOnlySequence<byte> bytes,
        string? contentType,
        McpGatewayFilter? filter,
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        string? mediaType = ExtractMediaType(contentType);
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await RewriteSseSequenceAsync(bytes, response, isToolsList: true, filter, maxRequestBodyBytes, ct)
                .ConfigureAwait(false);
            return;
        }

        RecyclableMemoryStream transformed = McpRecyclableStreams.Manager.GetStream("mcp.tunnel.transformed");
        await using (transformed.ConfigureAwait(false))
        {
            ReadOnlySequence<byte> output = McpGateway.TryTransformJsonPayload(bytes, isToolsList: true, filter, transformed)
                ? transformed.GetReadOnlySequence()
                : bytes;
            await McpRecyclableStreams.WriteSequenceAsync(response.Body, output, ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static Task RewriteSseMemoryAsync(
        ReadOnlyMemory<byte> sseBytes,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        int maxRequestBodyBytes,
        CancellationToken ct) =>
        RewriteSseSequenceAsync(new ReadOnlySequence<byte>(sseBytes), response, isToolsList, filter, maxRequestBodyBytes, ct);

    private static async Task RewriteSseSequenceAsync(
        ReadOnlySequence<byte> sseBytes,
        HttpResponse response,
        bool isToolsList,
        McpGatewayFilter? filter,
        int maxRequestBodyBytes,
        CancellationToken ct)
    {
        ReadOnlySequenceStream stream = new(sseBytes);
        await using (stream.ConfigureAwait(false))
        {
            McpGateway.BoundedSseStream bounded = new(stream, maxRequestBodyBytes);
            await using (bounded.ConfigureAwait(false))
            {
                await McpGateway.RewriteSseStreamAsync(bounded, response, isToolsList, filter, ct).ConfigureAwait(false);
            }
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

    private sealed class ReadOnlySequenceStream(ReadOnlySequence<byte> sequence) : Stream
    {
        private SequencePosition _position = sequence.Start;
        private long _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => sequence.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int copied = 0;
            while (copied < buffer.Length)
            {
                if (!sequence.TryGet(ref _position, out ReadOnlyMemory<byte> memory, advance: false) || memory.IsEmpty)
                {
                    break;
                }

                int take = Math.Min(buffer.Length - copied, memory.Length);
                memory.Span[..take].CopyTo(buffer[copied..]);
                copied += take;
                _offset += take;
                _position = sequence.GetPosition(take, _position);
            }

            return copied;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
