using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Security;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Storage;
using Microsoft.IO;
using NATS.Client.Core;

namespace AgentSdk.Nats.Mcp;

/// <summary>
/// Host-side Core NATS responder that services <see cref="NatsMcpGatewayTunnel"/> requests using
/// host-local <see cref="ICredentialResolver"/> secrets, SSRF-hardened <see cref="SocketsHttpHandler"/>,
/// dual-side <see cref="McpGatewayFilter"/> enforcement, and <see cref="SecretRedactor"/> error scrubbing.
/// </summary>
public sealed class NatsMcpTunnelResponder : IAsyncDisposable
{
    /// <summary>Default maximum chunk size emitted per NATS streaming message (256 KiB).</summary>
    public const int DefaultMaxChunkBytes = 256 * 1024;

    private readonly INatsConnection _connection;
    private readonly SubjectRegistry _subjects;
    private readonly string _gatewayId;
    private readonly Dictionary<string, McpGatewayUpstream> _upstreams;
    private readonly ICredentialResolver? _credentialResolver;
    private readonly McpGatewayOptions _gatewayOptions;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly int _maxChunkBytes;
    private readonly List<INatsSub<byte[]>> _subscriptions = [];
    private readonly List<Task> _pumpTasks = [];
    private CancellationTokenSource? _cts;
    private int _started;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="NatsMcpTunnelResponder"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="subjects">Subject naming registry.</param>
    /// <param name="gatewayId">Logical gateway identifier scoping request subjects.</param>
    /// <param name="upstreams">Map of logical server names to host-local upstream definitions.</param>
    /// <param name="credentialResolver">Optional host-local credential resolver for in-memory secret injection.</param>
    /// <param name="gatewayOptions">Optional gateway security and payload-limit options.</param>
    /// <param name="httpClient">Optional HTTP client; when omitted, creates an SSRF-safe client via <see cref="McpGateway.CreateSafeHttpHandler"/>.</param>
    /// <param name="maxChunkBytes">Maximum chunk payload size for streaming replies (clamped against server <c>MaxPayload</c>).</param>
    public NatsMcpTunnelResponder(
        INatsConnection connection,
        SubjectRegistry subjects,
        string gatewayId,
        IReadOnlyDictionary<string, McpGatewayUpstream> upstreams,
        ICredentialResolver? credentialResolver = null,
        McpGatewayOptions? gatewayOptions = null,
        HttpClient? httpClient = null,
        int maxChunkBytes = DefaultMaxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayId);
        ArgumentNullException.ThrowIfNull(upstreams);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChunkBytes);

        _connection = connection;
        _subjects = subjects;
        _gatewayId = gatewayId;
        _upstreams = new Dictionary<string, McpGatewayUpstream>(upstreams, StringComparer.Ordinal);
        _credentialResolver = credentialResolver;
        _gatewayOptions = gatewayOptions ?? new McpGatewayOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_gatewayOptions.MaxRequestBodyBytes, nameof(gatewayOptions));

        if (httpClient is null)
        {
            _httpClient = new HttpClient(McpGateway.CreateSafeHttpHandler(_gatewayOptions), disposeHandler: true);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        _maxChunkBytes = maxChunkBytes;
    }

    /// <summary>
    /// Subscribes to <see cref="SubjectRegistry.McpRequestSubject"/> for every configured upstream and begins processing requests.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("NatsMcpTunnelResponder has already been started.");
        }

        CancellationTokenSource cts = new();
        _cts = cts;

        try
        {
            foreach (KeyValuePair<string, McpGatewayUpstream> pair in _upstreams)
            {
                string subject = _subjects.McpRequestSubject(_gatewayId, pair.Key);
                INatsSub<byte[]> sub = await _connection
                    .SubscribeCoreAsync(
                        subject,
                        queueGroup: null,
                        serializer: NatsRawSerializer<byte[]>.Default,
                        opts: null,
                        cancellationToken: ct)
                    .ConfigureAwait(false);
                _subscriptions.Add(sub);
                _pumpTasks.Add(RunPumpAsync(sub, pair.Value, cts.Token));
            }
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        foreach (INatsSub<byte[]> sub in _subscriptions)
        {
            await sub.DisposeAsync().ConfigureAwait(false);
        }

        _subscriptions.Clear();

        foreach (Task task in _pumpTasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        _pumpTasks.Clear();
        cts?.Dispose();

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task RunPumpAsync(INatsSub<byte[]> sub, McpGatewayUpstream upstream, CancellationToken ct)
    {
        await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
        {
            _ = ProcessMessageSafeAsync(msg, upstream, ct);
        }
    }

    private async Task ProcessMessageSafeAsync(NatsMsg<byte[]> msg, McpGatewayUpstream upstream, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(msg.ReplyTo))
        {
            return;
        }

        bool isStreaming = NatsMcpStreamChunkHeaders.TryGetStringHeader(msg.Headers, NatsMcpStreamChunkHeaders.Stream, out string? streamFlag)
            && string.Equals(streamFlag, "1", StringComparison.Ordinal);

        try
        {
            await HandleMessageAsync(msg, upstream, isStreaming, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException)
        {
            // Shutting down.
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            string safeMessage = SecretRedactor.Redact(ex.Message);
            await SendErrorReplyAsync(msg, isStreaming, 502, -32603, safeMessage, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleMessageAsync(
        NatsMsg<byte[]> msg,
        McpGatewayUpstream upstream,
        bool isStreaming,
        CancellationToken ct)
    {
        if (!await TryValidateRequestAsync(msg, upstream, isStreaming, ct).ConfigureAwait(false))
        {
            return;
        }

        string httpMethod = ResolveHttpMethod(msg.Headers);
        byte[] requestBytes = msg.Data ?? [];
        McpGatewayFilter? callerFilter = NatsMcpStreamChunkHeaders.ReadFilterHeaders(msg.Headers);
        McpGatewayFilter? hostFilter = upstream.ToolFilter;
        ParsedMcpRpcRequest rpc = string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            ? McpJsonRpcHeaderScanner.ParseRequest(requestBytes)
            : ParsedMcpRpcRequest.NonPost;

        if (!await TryPassRpcPolicyAsync(msg, rpc, callerFilter, hostFilter, isStreaming, ct).ConfigureAwait(false))
        {
            return;
        }

        NatsMcpStreamChunkHeaders.TryGetStringHeader(msg.Headers, NatsMcpStreamChunkHeaders.QueryString, out string? queryString);
        if (!TryBuildTargetUri(upstream.Endpoint, queryString, out Uri? targetUri) || targetUri is null)
        {
            await SendErrorReplyAsync(msg, isStreaming, 400, -32600, "Invalid upstream query string.", ct).ConfigureAwait(false);
            return;
        }

        using HttpRequestMessage outbound = await BuildOutboundRequestAsync(
            httpMethod, targetUri, msg.Headers, requestBytes, upstream, ct).ConfigureAwait(false);
        using HttpResponseMessage response = await _httpClient
            .SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (isStreaming)
        {
            await SendStreamingResponseAsync(msg, response, rpc.IsToolsList, callerFilter, hostFilter, ct).ConfigureAwait(false);
            return;
        }

        await SendUnaryResponseAsync(msg, response, rpc.IsToolsList, callerFilter, hostFilter, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryValidateRequestAsync(
        NatsMsg<byte[]> msg,
        McpGatewayUpstream upstream,
        bool isStreaming,
        CancellationToken ct)
    {
        if (!IsAllowedScheme(upstream.Endpoint))
        {
            await SendErrorReplyAsync(msg, isStreaming, 400, -32600, "Upstream endpoint scheme must be http or https.", ct)
                .ConfigureAwait(false);
            return false;
        }

        if (!IsSupportedMethod(ResolveHttpMethod(msg.Headers)))
        {
            await SendErrorReplyAsync(msg, isStreaming, 405, -32600, "Unsupported HTTP method.", ct).ConfigureAwait(false);
            return false;
        }

        if ((msg.Data?.Length ?? 0) > _gatewayOptions.MaxRequestBodyBytes)
        {
            await SendErrorReplyAsync(msg, isStreaming, 413, -32600, "Payload exceeds maximum allowed size.", ct)
                .ConfigureAwait(false);
            return false;
        }

        return true;
    }

    private async Task<bool> TryPassRpcPolicyAsync(
        NatsMsg<byte[]> msg,
        ParsedMcpRpcRequest rpc,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter,
        bool isStreaming,
        CancellationToken ct)
    {
        if (!rpc.IsValid)
        {
            await SendErrorReplyAsync(msg, isStreaming, 400, -32700, "Parse error.", ct).ConfigureAwait(false);
            return false;
        }

        if (IsBlockedByDualFilters(rpc, callerFilter, hostFilter))
        {
            string displayName = string.IsNullOrWhiteSpace(rpc.ToolName) ? "<missing>" : rpc.ToolName;
            ReadOnlyMemory<byte> denied = BuildJsonRpcErrorBytes(rpc.IdRawJson, -32601, $"Tool '{displayName}' is not permitted by gateway policy.");
            await SendSinglePayloadAsync(msg, isStreaming, 200, "application/json", denied, ct).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    private static HttpMethod ResolveHttpMethodSingleton(string httpMethod)
    {
        if (string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Post;
        }

        if (string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Get;
        }

        if (string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Delete;
        }

        return new HttpMethod(httpMethod);
    }

    private static string ResolveHttpMethod(NatsHeaders? headers) =>
        NatsMcpStreamChunkHeaders.TryGetStringHeader(headers, NatsMcpStreamChunkHeaders.HttpMethod, out string? method)
        && !string.IsNullOrWhiteSpace(method)
            ? method
            : "POST";

    private async Task<HttpRequestMessage> BuildOutboundRequestAsync(
        string httpMethod,
        Uri targetUri,
        NatsHeaders? headers,
        byte[] requestBytes,
        McpGatewayUpstream upstream,
        CancellationToken ct)
    {
        HttpMethod method = ResolveHttpMethodSingleton(httpMethod);
        HttpRequestMessage outbound = new(method, targetUri);

        if (string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            outbound.Content = new ByteArrayContent(requestBytes);
            NatsMcpStreamChunkHeaders.TryGetStringHeader(headers, NatsMcpStreamChunkHeaders.ContentType, out string? contentType);
            ReadOnlySpan<char> mediaTypeSpan = ExtractMediaTypeSpan(contentType);
            string mediaType = mediaTypeSpan.IsEmpty ? "application/json" : mediaTypeSpan.ToString();
            outbound.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        if (NatsMcpStreamChunkHeaders.TryGetStringHeader(headers, NatsMcpStreamChunkHeaders.Accept, out string? accept)
            && !string.IsNullOrWhiteSpace(accept))
        {
            outbound.Headers.TryAddWithoutValidation("Accept", accept);
        }
        else
        {
            outbound.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        }

        foreach (KeyValuePair<string, string> staticHeader in upstream.StaticHeaders)
        {
            outbound.Headers.Remove(staticHeader.Key);
            outbound.Headers.TryAddWithoutValidation(staticHeader.Key, staticHeader.Value);
        }

        if (_credentialResolver is not null && upstream.CredentialHeaders.Count > 0)
        {
            foreach (KeyValuePair<string, string> mapping in upstream.CredentialHeaders)
            {
                string? secret = await _credentialResolver.ResolveSecretAsync(mapping.Value, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(secret))
                {
                    outbound.Headers.Remove(mapping.Key);
                    outbound.Headers.TryAddWithoutValidation(mapping.Key, secret);
                }
            }
        }

        return outbound;
    }

    private async Task SendUnaryResponseAsync(
        NatsMsg<byte[]> msg,
        HttpResponseMessage response,
        bool isToolsList,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter,
        CancellationToken ct)
    {
        int statusCode = (int)response.StatusCode;
        string? contentType = response.Content.Headers.ContentType?.ToString();

        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Accepted)
        {
            NatsHeaders emptyHeaders = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameUnary, 0, statusCode, contentType);
            await msg.ReplyAsync([], emptyHeaders, replyTo: null, NatsRawSerializer<byte[]>.Default, opts: null, ct)
                .ConfigureAwait(false);
            return;
        }

        int maxAllowed = NatsMcpStreamChunkHeaders.ClampMaxPayload(_connection, _gatewayOptions.MaxRequestBodyBytes);
        byte[]? bytes = await ReadBoundedResponseBytesAsync(response.Content, maxAllowed, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            await SendErrorReplyAsync(msg, isStreaming: false, 413, -32600, "Payload exceeds maximum allowed size.", ct)
                .ConfigureAwait(false);
            return;
        }

        ReadOnlyMemory<byte> finalPayload = ApplyResponseTransformIfNeeded(bytes, contentType, response.IsSuccessStatusCode, isToolsList, callerFilter, hostFilter, out string? finalContentType);
        if (finalPayload.Length > maxAllowed)
        {
            await SendErrorReplyAsync(msg, isStreaming: false, 413, -32600, "Payload exceeds maximum allowed size.", ct)
                .ConfigureAwait(false);
            return;
        }

        NatsHeaders headers = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameUnary, 0, statusCode, finalContentType);
        await msg.ReplyAsync(finalPayload, headers, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
            .ConfigureAwait(false);
    }

    private async Task SendStreamingResponseAsync(
        NatsMsg<byte[]> msg,
        HttpResponseMessage response,
        bool isToolsList,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter,
        CancellationToken ct)
    {
        int statusCode = (int)response.StatusCode;
        string? contentType = response.Content.Headers.ContentType?.ToString();
        ReadOnlySpan<char> mediaType = ExtractMediaTypeSpan(contentType);
        int chunkLimit = NatsMcpStreamChunkHeaders.ClampMaxPayload(_connection, _maxChunkBytes);

        if (isToolsList && (callerFilter is not null || hostFilter is not null)
            && mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await StreamFilteredSseToolsListAsync(msg, response, chunkLimit, statusCode, contentType, callerFilter, hostFilter, ct)
                .ConfigureAwait(false);
            return;
        }

        await StreamRawResponseChunksAsync(msg, response, chunkLimit, statusCode, contentType, ct).ConfigureAwait(false);
    }

    private async Task StreamFilteredSseToolsListAsync(
        NatsMsg<byte[]> msg,
        HttpResponseMessage response,
        int chunkLimit,
        int statusCode,
        string? contentType,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter,
        CancellationToken ct)
    {
        byte[]? raw = await ReadBoundedResponseBytesAsync(response.Content, _gatewayOptions.MaxRequestBodyBytes, ct)
            .ConfigureAwait(false);
        if (raw is null)
        {
            await SendErrorReplyAsync(msg, isStreaming: true, 413, -32600, "Payload exceeds maximum allowed size.", ct)
                .ConfigureAwait(false);
            return;
        }

        using RecyclableMemoryStream filteredStream = FilterSseToolsList(raw, callerFilter, hostFilter);
        int seq = 0;
        foreach (ReadOnlyMemory<byte> segment in filteredStream.GetReadOnlySequence())
        {
            seq = await PublishChunksAsync(msg.ReplyTo!, segment, chunkLimit, statusCode, contentType, seq, ct)
                .ConfigureAwait(false);
        }

        await PublishEofAsync(msg.ReplyTo!, statusCode, contentType, seq, ct).ConfigureAwait(false);
    }

    private async Task StreamRawResponseChunksAsync(
        NatsMsg<byte[]> msg,
        HttpResponseMessage response,
        int chunkLimit,
        int statusCode,
        string? contentType,
        CancellationToken ct)
    {
        int seq = 0;
        Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkLimit);
            long totalRead = 0;
            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, chunkLimit), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                    if (totalRead > _gatewayOptions.MaxRequestBodyBytes)
                    {
                        await SendErrorReplyAsync(msg, isStreaming: true, 413, -32600, "Payload exceeds maximum allowed size.", ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    ReadOnlyMemory<byte> chunk = buffer.AsMemory(0, read);
                    NatsHeaders chunkHeaders = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameChunk, seq++, statusCode, contentType);
                    await _connection
                        .PublishAsync(msg.ReplyTo!, chunk, chunkHeaders, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        await PublishEofAsync(msg.ReplyTo!, statusCode, contentType, seq, ct).ConfigureAwait(false);
    }

    private async Task<int> PublishChunksAsync(
        string replyTo,
        ReadOnlyMemory<byte> payload,
        int chunkLimit,
        int statusCode,
        string? contentType,
        int startSeq,
        CancellationToken ct)
    {
        int seq = startSeq;
        int offset = 0;
        while (offset < payload.Length)
        {
            int count = Math.Min(chunkLimit, payload.Length - offset);
            ReadOnlyMemory<byte> slice = payload.Slice(offset, count);
            NatsHeaders chunkHeaders = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameChunk, seq++, statusCode, contentType);
            await _connection
                .PublishAsync(replyTo, slice, chunkHeaders, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
                .ConfigureAwait(false);
            offset += count;
        }

        return seq;
    }

    private Task PublishEofAsync(string replyTo, int statusCode, string? contentType, int seq, CancellationToken ct)
    {
        NatsHeaders eofHeaders = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameEof, seq, statusCode, contentType);
        return _connection
            .PublishAsync(replyTo, eofHeaders, replyTo: null, opts: null, ct)
            .AsTask();
    }

    private async Task SendSinglePayloadAsync(
        NatsMsg<byte[]> msg,
        bool isStreaming,
        int statusCode,
        string contentType,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        if (!isStreaming)
        {
            NatsHeaders headers = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameUnary, 0, statusCode, contentType);
            await msg.ReplyAsync(payload, headers, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
                .ConfigureAwait(false);
            return;
        }

        NatsHeaders chunkHeaders = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameChunk, 0, statusCode, contentType);
        await _connection
            .PublishAsync(msg.ReplyTo!, payload, chunkHeaders, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
            .ConfigureAwait(false);
        await PublishEofAsync(msg.ReplyTo!, statusCode, contentType, 1, ct).ConfigureAwait(false);
    }

    private async Task SendErrorReplyAsync(
        NatsMsg<byte[]> msg,
        bool isStreaming,
        int statusCode,
        int jsonRpcCode,
        string message,
        CancellationToken ct)
    {
        string safeMessage = SecretRedactor.Redact(message);
        NatsHeaders headers = CreateFrameHeaders(NatsMcpStreamChunkHeaders.FrameError, 0, statusCode, "application/json");
        headers[NatsMcpStreamChunkHeaders.Error] = safeMessage;
        ReadOnlyMemory<byte> payload = BuildJsonRpcErrorBytes(idRawJson: null, jsonRpcCode, safeMessage);

        if (!isStreaming)
        {
            await msg.ReplyAsync(payload, headers, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
                .ConfigureAwait(false);
            return;
        }

        await _connection
            .PublishAsync(msg.ReplyTo!, payload, headers, replyTo: null, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts: null, ct)
            .ConfigureAwait(false);
        await PublishEofAsync(msg.ReplyTo!, statusCode, "application/json", 1, ct).ConfigureAwait(false);
    }

    private static NatsHeaders CreateFrameHeaders(string frame, int seq, int statusCode, string? contentType)
    {
        NatsHeaders headers = new()
        {
            [NatsMcpStreamChunkHeaders.Frame] = frame,
            [NatsMcpStreamChunkHeaders.Seq] = seq.ToString(CultureInfo.InvariantCulture),
            [NatsMcpStreamChunkHeaders.StatusCode] = statusCode.ToString(CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrWhiteSpace(contentType))
        {
            headers[NatsMcpStreamChunkHeaders.ContentType] = contentType;
        }

        return headers;
    }

    private static ReadOnlyMemory<byte> ApplyResponseTransformIfNeeded(
        byte[] bytes,
        string? contentType,
        bool isSuccess,
        bool isToolsList,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter,
        out string? finalContentType)
    {
        finalContentType = contentType;
        if (!isSuccess || bytes.Length == 0)
        {
            return bytes;
        }

        ReadOnlySpan<char> mediaType = ExtractMediaTypeSpan(contentType);
        bool looksLikeJson = mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || (!mediaType.IsEmpty && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            || bytes[0] is (byte)'{' or (byte)'[';

        if (!looksLikeJson)
        {
            return bytes;
        }

        finalContentType = "application/json";
        if (isToolsList && (callerFilter is not null || hostFilter is not null))
        {
            return FilterToolsListJson(bytes, callerFilter, hostFilter);
        }

        return bytes;
    }

    private static RecyclableMemoryStream FilterSseToolsList(byte[] sseBytes, McpGatewayFilter? callerFilter, McpGatewayFilter? hostFilter)
    {
        RecyclableMemoryStream output = NatsRecyclableStreams.GetStream("nats.mcp.sse.filter");
        using MemoryStream stream = new(sseBytes, writable: false);
        SseParser<ReadOnlyMemory<byte>> parser = SseParser.Create(
            stream,
            (eventType, data) => FilterSseDataPayload(data, callerFilter, hostFilter));

        foreach (SseItem<ReadOnlyMemory<byte>> item in parser.Enumerate())
        {
            if (!string.IsNullOrEmpty(item.EventType) && !string.Equals(item.EventType, SseParser.EventTypeDefault, StringComparison.Ordinal))
            {
                output.Write("event: "u8);
                WriteUtf8(output, item.EventType);
                output.WriteByte((byte)'\n');
            }

            if (!string.IsNullOrEmpty(item.EventId))
            {
                output.Write("id: "u8);
                WriteUtf8(output, item.EventId);
                output.WriteByte((byte)'\n');
            }

            output.Write("data: "u8);
            output.Write(item.Data.Span);
            output.Write("\n\n"u8);
        }

        output.Position = 0;
        return output;
    }

    private static ReadOnlyMemory<byte> FilterSseDataPayload(
        ReadOnlySpan<byte> data,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter)
    {
        if (data.IsEmpty)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        ReadOnlySpan<byte> trimmed = TrimAsciiWhitespace(data);
        if (!trimmed.IsEmpty && trimmed[0] is (byte)'{' or (byte)'[')
        {
            return FilterToolsListJson(data.ToArray(), callerFilter, hostFilter);
        }

        return data.ToArray();
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        while (start < span.Length && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            start++;
        }

        int end = span.Length;
        while (end > start && span[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            end--;
        }

        return span[start..end];
    }

    private static void WriteUtf8(Stream output, string value)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= 256)
        {
            Span<byte> stack = stackalloc byte[256];
            int written = Encoding.UTF8.GetBytes(value, stack);
            output.Write(stack[..written]);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(value, rented);
            output.Write(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static ReadOnlyMemory<byte> FilterToolsListJson(ReadOnlyMemory<byte> utf8Json, McpGatewayFilter? callerFilter, McpGatewayFilter? hostFilter)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("result"u8, out JsonElement result)
                || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("tools"u8, out JsonElement tools)
                || tools.ValueKind != JsonValueKind.Array)
            {
                return utf8Json;
            }

            ArrayBufferWriter<byte> buffer = new();
            using (Utf8JsonWriter writer = new(buffer))
            {
                writer.WriteStartObject();
                foreach (JsonProperty rootProp in doc.RootElement.EnumerateObject())
                {
                    if (!rootProp.NameEquals("result"u8))
                    {
                        rootProp.WriteTo(writer);
                        continue;
                    }

                    writer.WritePropertyName("result"u8);
                    WriteFilteredToolsResult(writer, result, callerFilter, hostFilter);
                }

                writer.WriteEndObject();
            }

            return buffer.WrittenMemory;
        }
        catch (JsonException)
        {
            return utf8Json;
        }
    }

    private static void WriteFilteredToolsResult(
        Utf8JsonWriter writer,
        JsonElement result,
        McpGatewayFilter? callerFilter,
        McpGatewayFilter? hostFilter)
    {
        writer.WriteStartObject();
        foreach (JsonProperty resultProp in result.EnumerateObject())
        {
            if (!resultProp.NameEquals("tools"u8))
            {
                resultProp.WriteTo(writer);
                continue;
            }

            writer.WritePropertyName("tools"u8);
            writer.WriteStartArray();
            foreach (JsonElement tool in resultProp.Value.EnumerateArray())
            {
                if (tool.ValueKind == JsonValueKind.Object
                    && tool.TryGetProperty("name"u8, out JsonElement nameElement)
                    && nameElement.ValueKind == JsonValueKind.String
                    && nameElement.GetString() is { } name
                    && IsAllowedByDualFilters(name, callerFilter, hostFilter))
                {
                    tool.WriteTo(writer);
                }
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static async Task<byte[]?> ReadBoundedResponseBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
        {
            return null;
        }

        Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            RecyclableMemoryStream output = NatsRecyclableStreams.GetStream("nats.mcp.response");
            await using (output.ConfigureAwait(false))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
                try
                {
                    long total = 0;
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            if (output.Length == 0)
                            {
                                return [];
                            }

                            byte[] result = GC.AllocateUninitializedArray<byte>(checked((int)output.Length));
                            output.GetReadOnlySequence().CopyTo(result);
                            return result;
                        }

                        total += read;
                        if (total > maxBytes)
                        {
                            return null;
                        }

                        output.Write(buffer.AsSpan(0, read));
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    private static bool TryBuildTargetUri(Uri baseEndpoint, string? queryString, out Uri? targetUri)
    {
        if (string.IsNullOrEmpty(queryString))
        {
            targetUri = baseEndpoint;
            return true;
        }

        if (!queryString.StartsWith('?') || queryString.Contains('#', StringComparison.Ordinal))
        {
            targetUri = null;
            return false;
        }

        UriBuilder builder = new(baseEndpoint) { Query = queryString[1..] };
        Uri candidate = builder.Uri;
        bool sameOrigin = IsAllowedScheme(candidate)
            && string.Equals(candidate.Scheme, baseEndpoint.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Authority, baseEndpoint.Authority, StringComparison.OrdinalIgnoreCase);

        targetUri = sameOrigin ? candidate : null;
        return sameOrigin;
    }

    private static bool IsAllowedByDualFilters(string toolName, McpGatewayFilter? callerFilter, McpGatewayFilter? hostFilter) =>
        (callerFilter is null || callerFilter.IsAllowed(toolName))
        && (hostFilter is null || hostFilter.IsAllowed(toolName));

    private static bool IsBlockedByDualFilters(ParsedMcpRpcRequest rpc, McpGatewayFilter? callerFilter, McpGatewayFilter? hostFilter) =>
        (callerFilter is not null || hostFilter is not null)
        && string.Equals(rpc.Method, "tools/call", StringComparison.Ordinal)
        && (string.IsNullOrWhiteSpace(rpc.ToolName) || !IsAllowedByDualFilters(rpc.ToolName, callerFilter, hostFilter));

    private static bool IsAllowedScheme(Uri uri) =>
        uri.IsAbsoluteUri
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static bool IsSupportedMethod(string method) =>
        string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
        || string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
        || string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> ExtractMediaTypeSpan(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return ReadOnlySpan<char>.Empty;
        }

        ReadOnlySpan<char> span = contentType.AsSpan();
        int separator = span.IndexOf(';');
        return (separator >= 0 ? span[..separator] : span).Trim();
    }

    private static ReadOnlyMemory<byte> BuildJsonRpcErrorBytes(string? idRawJson, int code, string message)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error"u8);
            writer.WriteStartObject();
            writer.WriteNumber("code"u8, code);
            writer.WriteString("message"u8, message);
            writer.WriteEndObject();
            writer.WritePropertyName("id"u8);
            if (idRawJson is not null)
            {
                writer.WriteRawValue(idRawJson);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }
}
