using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentSdk.Abstractions.Security;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Telemetry;
using NATS.Client.Core;

namespace AgentSdk.Nats.Mcp;

/// <summary>
/// Core NATS implementation of <see cref="IMcpUpstreamTunnel"/> supporting both unary request/reply
/// and <c>NewInbox()</c> chunked/SSE streaming terminated by an empty-payload <c>StopOnEmptyMsg</c> sentinel.
/// </summary>
/// <remarks>
/// Loopback gateway capability tokens are never carried in subjects, headers, or bodies.
/// </remarks>
public sealed class NatsMcpGatewayTunnel : IMcpUpstreamTunnel
{
    /// <summary>Default maximum payload size permitted across unary or streamed MCP responses (4 MiB).</summary>
    public const int DefaultMaxPayloadBytes = McpGatewayOptions.DefaultMaxRequestBodyBytes;

    private readonly INatsConnection _connection;
    private readonly SubjectRegistry _subjects;
    private readonly string _gatewayId;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _streamStartUpTimeout;
    private readonly TimeSpan _streamIdleTimeout;
    private readonly int _maxPayloadBytes;

    /// <summary>
    /// Initializes a new <see cref="NatsMcpGatewayTunnel"/> bound to <paramref name="gatewayId"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="subjects">Subject naming registry.</param>
    /// <param name="gatewayId">Logical gateway identifier scoping request subjects.</param>
    /// <param name="requestTimeout">Optional timeout for unary requests (default 30 seconds).</param>
    /// <param name="streamStartUpTimeout">Optional timeout awaiting the first streamed frame (default 15 seconds).</param>
    /// <param name="streamIdleTimeout">Optional idle timeout between streamed frames (default 30 seconds).</param>
    /// <param name="maxPayloadBytes">Maximum permitted payload bytes (clamped against NATS server <c>MaxPayload</c>).</param>
    public NatsMcpGatewayTunnel(
        INatsConnection connection,
        SubjectRegistry subjects,
        string gatewayId,
        TimeSpan? requestTimeout = null,
        TimeSpan? streamStartUpTimeout = null,
        TimeSpan? streamIdleTimeout = null,
        int maxPayloadBytes = DefaultMaxPayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _connection = connection;
        _subjects = subjects;
        _gatewayId = gatewayId;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        _streamStartUpTimeout = streamStartUpTimeout ?? TimeSpan.FromSeconds(15);
        _streamIdleTimeout = streamIdleTimeout ?? TimeSpan.FromSeconds(30);
        _maxPayloadBytes = maxPayloadBytes;
    }

    /// <inheritdoc />
    public async Task<McpTunnelResponse> SendUnaryAsync(McpTunnelRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ServerName))
        {
            throw new ArgumentException("ServerName must not be empty or whitespace.", nameof(request));
        }

        int clampedLimit = NatsMcpStreamChunkHeaders.ClampMaxPayload(_connection, _maxPayloadBytes);
        if (request.Body.Length > clampedLimit)
        {
            return CreateErrorResponse(413, -32600, "Tunnel request payload exceeds maximum allowed size.");
        }

        string subject = _subjects.McpRequestSubject(_gatewayId, request.ServerName);
        NatsHeaders headers = BuildRequestHeaders(request, isStreaming: false);
        NatsSubOpts replyOpts = new()
        {
            Timeout = _requestTimeout,
            ThrowIfNoResponders = true,
        };

        NatsMsg<byte[]> reply = await _connection
            .RequestAsync<byte[], byte[]>(
                subject,
                request.Body.IsEmpty ? [] : request.Body.ToArray(),
                headers,
                NatsRawSerializer<byte[]>.Default,
                NatsRawSerializer<byte[]>.Default,
                requestOpts: null,
                replyOpts: replyOpts,
                cancellationToken: ct)
            .ConfigureAwait(false);

        return MapReplyToResponse(reply, _maxPayloadBytes);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<McpTunnelResponse> SendStreamingAsync(
        McpTunnelRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ServerName))
        {
            throw new ArgumentException("ServerName must not be empty or whitespace.", nameof(request));
        }

        int clampedLimit = NatsMcpStreamChunkHeaders.ClampMaxPayload(_connection, _maxPayloadBytes);
        if (request.Body.Length > clampedLimit)
        {
            yield return CreateErrorResponse(413, -32600, "Tunnel request payload exceeds maximum allowed size.");
            yield break;
        }

        string inbox = _connection.NewInbox();
        NatsSubOpts subOpts = new()
        {
            StopOnEmptyMsg = true,
            StartUpTimeout = _streamStartUpTimeout,
            IdleTimeout = _streamIdleTimeout,
        };

        INatsSub<byte[]> sub = await _connection
            .SubscribeCoreAsync<byte[]>(
                inbox,
                queueGroup: null,
                serializer: NatsRawSerializer<byte[]>.Default,
                opts: subOpts,
                cancellationToken: ct)
            .ConfigureAwait(false);

        await using (sub.ConfigureAwait(false))
        {
            string subject = _subjects.McpRequestSubject(_gatewayId, request.ServerName);
            NatsHeaders headers = BuildRequestHeaders(request, isStreaming: true);

            await _connection
                .PublishAsync(
                    subject,
                    request.Body.IsEmpty ? [] : request.Body.ToArray(),
                    headers,
                    replyTo: inbox,
                    serializer: NatsRawSerializer<byte[]>.Default,
                    opts: null,
                    cancellationToken: ct)
                .ConfigureAwait(false);

            await foreach (McpTunnelResponse frame in ReadStreamFramesAsync(sub, ct).ConfigureAwait(false))
            {
                yield return frame;
            }
        }
    }

    private async IAsyncEnumerable<McpTunnelResponse> ReadStreamFramesAsync(
        INatsSub<byte[]> sub,
        [EnumeratorCancellation] CancellationToken ct)
    {
        long totalBytes = 0;
        int expectedSeq = 0;

        await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (TryEvaluateTerminalFrame(msg, expectedSeq, out McpTunnelResponse? terminal))
            {
                if (terminal is not null)
                {
                    yield return terminal;
                }

                yield break;
            }

            expectedSeq++;
            byte[] data = msg.Data ?? [];
            totalBytes += data.Length;
            if (totalBytes > _maxPayloadBytes)
            {
                yield return CreateErrorResponse(413, -32600, "Streamed response exceeds maximum allowed size.");
                yield break;
            }

            int statusCode = NatsMcpStreamChunkHeaders.TryGetIntHeader(msg.Headers, NatsMcpStreamChunkHeaders.StatusCode, out int parsedStatus)
                ? parsedStatus
                : 200;
            NatsMcpStreamChunkHeaders.TryGetStringHeader(msg.Headers, NatsMcpStreamChunkHeaders.ContentType, out string? contentType);

            yield return new McpTunnelResponse { StatusCode = statusCode, ContentType = contentType, Body = data };
        }
    }

    private static bool TryEvaluateTerminalFrame(NatsMsg<byte[]> msg, int expectedSeq, out McpTunnelResponse? terminalResponse)
    {
        string frameKind = NatsMcpStreamChunkHeaders.TryGetStringHeader(msg.Headers, NatsMcpStreamChunkHeaders.Frame, out string? rawFrame)
            && rawFrame is not null
            ? rawFrame
            : NatsMcpStreamChunkHeaders.FrameChunk;

        if (string.Equals(frameKind, NatsMcpStreamChunkHeaders.FrameEof, StringComparison.OrdinalIgnoreCase))
        {
            terminalResponse = null;
            return true;
        }

        if (NatsMcpStreamChunkHeaders.TryGetIntHeader(msg.Headers, NatsMcpStreamChunkHeaders.Seq, out int seq)
            && seq != expectedSeq)
        {
            terminalResponse = CreateErrorResponse(502, -32603, "Stream chunk sequence mismatch.");
            return true;
        }

        if (string.Equals(frameKind, NatsMcpStreamChunkHeaders.FrameError, StringComparison.OrdinalIgnoreCase))
        {
            int errorStatus = NatsMcpStreamChunkHeaders.TryGetIntHeader(msg.Headers, NatsMcpStreamChunkHeaders.StatusCode, out int sc)
                ? sc
                : 502;
            string errorText = NatsMcpStreamChunkHeaders.TryGetStringHeader(msg.Headers, NatsMcpStreamChunkHeaders.Error, out string? err)
                ? SecretRedactor.Redact(err)
                : "Upstream tunnel stream error.";
            terminalResponse = CreateErrorResponse(errorStatus, -32603, errorText);
            return true;
        }

        if (msg.Data is null || msg.Data.Length == 0)
        {
            terminalResponse = null;
            return true;
        }

        terminalResponse = null;
        return false;
    }

    private static NatsHeaders BuildRequestHeaders(McpTunnelRequest request, bool isStreaming)
    {
        NatsHeaders headers = new()
        {
            [NatsMcpStreamChunkHeaders.ServerName] = request.ServerName,
            [NatsMcpStreamChunkHeaders.HttpMethod] = request.HttpMethod,
        };

        if (!string.IsNullOrEmpty(request.QueryString))
        {
            headers[NatsMcpStreamChunkHeaders.QueryString] = request.QueryString;
        }

        if (!string.IsNullOrEmpty(request.ContentType))
        {
            headers[NatsMcpStreamChunkHeaders.ContentType] = request.ContentType;
        }

        if (!string.IsNullOrEmpty(request.Accept))
        {
            headers[NatsMcpStreamChunkHeaders.Accept] = request.Accept;
        }

        if (isStreaming)
        {
            headers[NatsMcpStreamChunkHeaders.Stream] = "1";
        }

        NatsMcpStreamChunkHeaders.ApplyFilterHeaders(headers, request.ToolFilter);
        NatsTracePropagator.Inject(Activity.Current, headers);
        return headers;
    }

    private static McpTunnelResponse MapReplyToResponse(NatsMsg<byte[]> reply, int maxPayloadBytes)
    {
        int statusCode = NatsMcpStreamChunkHeaders.TryGetIntHeader(reply.Headers, NatsMcpStreamChunkHeaders.StatusCode, out int parsedStatus)
            ? parsedStatus
            : 200;
        NatsMcpStreamChunkHeaders.TryGetStringHeader(reply.Headers, NatsMcpStreamChunkHeaders.ContentType, out string? contentType);
        NatsMcpStreamChunkHeaders.TryGetStringHeader(reply.Headers, NatsMcpStreamChunkHeaders.Frame, out string? frameKind);

        if (string.Equals(frameKind, NatsMcpStreamChunkHeaders.FrameError, StringComparison.OrdinalIgnoreCase))
        {
            string message = NatsMcpStreamChunkHeaders.TryGetStringHeader(reply.Headers, NatsMcpStreamChunkHeaders.Error, out string? err)
                ? SecretRedactor.Redact(err)
                : "Upstream tunnel request failed.";
            return CreateErrorResponse(statusCode, -32603, message);
        }

        byte[] body = reply.Data ?? [];
        if (body.Length > maxPayloadBytes)
        {
            return CreateErrorResponse(413, -32600, "Tunnel response payload exceeds maximum allowed size.");
        }

        return new McpTunnelResponse
        {
            StatusCode = statusCode,
            ContentType = contentType,
            Body = body,
        };
    }

    private static McpTunnelResponse CreateErrorResponse(int statusCode, int jsonRpcCode, string message)
    {
        string safeMessage = SecretRedactor.Redact(message);
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error"u8);
            writer.WriteStartObject();
            writer.WriteNumber("code"u8, jsonRpcCode);
            writer.WriteString("message"u8, safeMessage);
            writer.WriteEndObject();
            writer.WriteNull("id"u8);
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WriteEndObject();
        }

        return new McpTunnelResponse
        {
            StatusCode = statusCode,
            ContentType = "application/json",
            Body = buffer.WrittenSpan.ToArray(),
        };
    }
}
