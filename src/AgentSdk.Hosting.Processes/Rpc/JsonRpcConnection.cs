using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Rpc;

/// <summary>
/// NativeAOT-safe JSON-RPC 2.0 bidirectional multiplexer over an <see cref="ILineWriter"/>.
/// </summary>
/// <remarks>
/// Pending outbound requests are tracked in a concurrent dictionary keyed by monotonic integer ID and bounded by
/// <c>maxPendingRequests</c>. Each entry is inserted before writing the frame (eliminating response-before-registration
/// races) and removed on write failure, caller cancellation, timeout, inbound response arrival,
/// <see cref="FailAllPending"/>, or <see cref="Dispose"/>. Connections must invoke <see cref="FailAllPending"/> when
/// the child process exits so in-flight waiters fail fast instead of hanging indefinitely.
/// </remarks>
public sealed class JsonRpcConnection : IDisposable
{
    private const int MethodNotFoundCode = -32601;
    private const int InternalErrorCode = -32603;
    private const int DefaultMaxPendingRequests = 128;

    private static readonly JsonElement s_emptyObject = ParseStaticElement("{}"u8);
    private static readonly ReadOnlyMemory<byte> s_nullJson = "null"u8.ToArray();

    private readonly ILineWriter _writer;
    private readonly IJsonRpcRequestHandler? _requestHandler;
    private readonly Func<string, JsonElement, CancellationToken, ValueTask>? _notificationHandler;
    private readonly int _maxPendingRequests;
    private readonly TimeSpan? _defaultRequestTimeout;
    private readonly ConcurrentDictionary<long, PendingRequest> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private long _nextId;
    private int _pendingCount;
    private int _disposed;

    /// <summary>Gets the number of outbound JSON-RPC requests currently awaiting a response.</summary>
    public int PendingRequestCount => _pending.Count;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonRpcConnection"/> class.
    /// </summary>
    /// <param name="writer">The line writer used to transmit outbound JSON-RPC frames.</param>
    /// <param name="requestHandler">Optional handler invoked for inbound JSON-RPC requests.</param>
    /// <param name="notificationHandler">Optional callback invoked for inbound JSON-RPC notifications.</param>
    /// <param name="maxPendingRequests">Maximum number of concurrent in-flight outbound requests permitted.</param>
    /// <param name="defaultRequestTimeout">Optional default timeout applied to each outbound request.</param>
    public JsonRpcConnection(
        ILineWriter writer,
        IJsonRpcRequestHandler? requestHandler = null,
        Func<string, JsonElement, CancellationToken, ValueTask>? notificationHandler = null,
        int maxPendingRequests = DefaultMaxPendingRequests,
        TimeSpan? defaultRequestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingRequests);
        if (defaultRequestTimeout is TimeSpan timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultRequestTimeout),
                defaultRequestTimeout,
                "Default request timeout must be strictly positive.");
        }

        _writer = writer;
        _requestHandler = requestHandler;
        _notificationHandler = notificationHandler;
        _maxPendingRequests = maxPendingRequests;
        _defaultRequestTimeout = defaultRequestTimeout;
    }

    /// <summary>
    /// Sends a JSON-RPC 2.0 request and awaits the peer's cloned <c>result</c> element.
    /// </summary>
    /// <remarks>
    /// The returned <see cref="JsonElement"/> is cloned so it remains valid after the inbound
    /// <see cref="JsonDocument"/> is disposed. Canceling <paramref name="ct"/> removes the pending entry
    /// and transitions the returned task to canceled without waiting for a peer response.
    /// </remarks>
    /// <param name="method">The RPC method name.</param>
    /// <param name="writeParams">Optional callback writing the <c>params</c> value via <see cref="Utf8JsonWriter"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A cloned <see cref="JsonElement"/> containing the peer's <c>result</c> payload.</returns>
    public async Task<JsonElement> SendRequestAsync(
        string method,
        Action<Utf8JsonWriter>? writeParams = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        long id = ReservePendingRequest(method, out TaskCompletionSource<JsonElement> tcs);
        ReadOnlyMemory<byte> payload = SerializeRequest(id, method, writeParams);

        using CancellationTokenSource? timeoutCts = _defaultRequestTimeout is TimeSpan timeout
            ? CreateTimeoutTokenSource(timeout, ct)
            : null;
        CancellationToken effectiveCt = timeoutCts?.Token ?? ct;

        try
        {
            await WriteFrameAsync(payload, effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            TryRemovePending(id, out _);
            throw new TimeoutException($"JSON-RPC request '{method}' timed out after {_defaultRequestTimeout}.", ex);
        }
        catch
        {
            TryRemovePending(id, out _);
            throw;
        }

        return await AwaitPendingResponseAsync(id, method, tcs, timeoutCts, effectiveCt, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a JSON-RPC 2.0 notification (no response expected).
    /// </summary>
    /// <param name="method">The notification method name.</param>
    /// <param name="writeParams">Optional callback writing the <c>params</c> value via <see cref="Utf8JsonWriter"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public async ValueTask SendNotificationAsync(
        string method,
        Action<Utf8JsonWriter>? writeParams = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            json.WriteString("jsonrpc"u8, "2.0"u8);
            json.WriteString("method"u8, method);
            if (writeParams is not null)
            {
                json.WritePropertyName("params"u8);
                writeParams(json);
            }

            json.WriteEndObject();
        }

        await WriteFrameAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Processes a single inbound UTF-8 JSON-RPC 2.0 frame, routing responses, requests, or notifications.
    /// </summary>
    /// <param name="utf8Line">UTF-8 bytes of a single JSON-RPC message excluding line terminators.</param>
    /// <param name="ct">Cancellation token.</param>
    public async ValueTask ProcessInboundLineAsync(ReadOnlyMemory<byte> utf8Line, CancellationToken ct = default)
    {
        if (IsWhitespaceOnly(utf8Line.Span))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Line);
        }
        catch (JsonException ex)
        {
            throw new AgentProtocolException("Failed to parse inbound JSON-RPC frame.", ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new AgentProtocolException("Inbound JSON-RPC frame must be a JSON object.");
            }

            bool hasMethod = root.TryGetProperty("method"u8, out JsonElement methodElement);
            bool hasId = root.TryGetProperty("id"u8, out JsonElement idElement);

            if (hasMethod)
            {
                await DispatchInboundMethodAsync(root, methodElement, hasId, idElement, ct).ConfigureAwait(false);
                return;
            }

            if (hasId)
            {
                HandleInboundResponse(idElement, root);
                return;
            }

            throw new AgentProtocolException("Inbound JSON-RPC frame contained neither 'method' nor 'id'.");
        }
    }

    /// <summary>
    /// Fails all currently pending outbound requests with the supplied exception.
    /// </summary>
    /// <remarks>
    /// Called on child process exit and during <see cref="Dispose"/> so every in-flight
    /// <see cref="SendRequestAsync"/> waiter observes a terminal failure immediately.
    /// </remarks>
    /// <param name="exception">The exception describing why pending requests cannot complete.</param>
    public void FailAllPending(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        foreach (long id in _pending.Keys)
        {
            if (TryRemovePending(id, out PendingRequest? pending))
            {
                pending!.Completion.TrySetException(exception);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FailAllPending(new ObjectDisposedException(nameof(JsonRpcConnection)));
        _writeLock.Dispose();
    }

    private long ReservePendingRequest(string method, out TaskCompletionSource<JsonElement> tcs)
    {
        if (Interlocked.Increment(ref _pendingCount) > _maxPendingRequests)
        {
            Interlocked.Decrement(ref _pendingCount);
            throw new AgentProtocolException(
                $"JSON-RPC connection reached maximum pending request limit of {_maxPendingRequests}.");
        }

        long id = Interlocked.Increment(ref _nextId);
        tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, new PendingRequest(method, tcs)))
        {
            Interlocked.Decrement(ref _pendingCount);
            throw new InvalidOperationException($"Duplicate JSON-RPC request identifier '{id}'.");
        }

        return id;
    }

    private bool TryRemovePending(long id, out PendingRequest? pending)
    {
        if (_pending.TryRemove(id, out pending))
        {
            Interlocked.Decrement(ref _pendingCount);
            return true;
        }

        return false;
    }

    private async Task<JsonElement> AwaitPendingResponseAsync(
        long id,
        string method,
        TaskCompletionSource<JsonElement> tcs,
        CancellationTokenSource? timeoutCts,
        CancellationToken effectiveCt,
        CancellationToken callerCt)
    {
        using CancellationTokenRegistration registration = effectiveCt.Register(
            static state =>
            {
                var (connection, requestId, token) = ((JsonRpcConnection, long, CancellationToken))state!;
                if (connection.TryRemovePending(requestId, out PendingRequest? pending))
                {
                    pending!.Completion.TrySetCanceled(token);
                }
            },
            (this, id, effectiveCt));

        try
        {
            // PendingRequest completion TCS is created and completed within this JsonRpcConnection instance.
#pragma warning disable VSTHRD003
            return await tcs.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
        {
            throw new TimeoutException($"JSON-RPC request '{method}' timed out after {_defaultRequestTimeout}.", ex);
        }
    }

    private async ValueTask DispatchInboundMethodAsync(
        JsonElement root,
        JsonElement methodElement,
        bool hasId,
        JsonElement idElement,
        CancellationToken ct)
    {
        if (methodElement.ValueKind != JsonValueKind.String)
        {
            throw new AgentProtocolException("Inbound JSON-RPC 'method' property must be a string.");
        }

        string method = methodElement.GetString() ?? string.Empty;
        JsonElement parameters = root.TryGetProperty("params"u8, out JsonElement paramsElement)
            ? paramsElement.Clone()
            : s_emptyObject;

        if (hasId)
        {
            JsonElement clonedId = idElement.Clone();
            await HandleInboundRequestAsync(clonedId, method, parameters, ct).ConfigureAwait(false);
        }
        else if (_notificationHandler is not null)
        {
            await _notificationHandler(method, parameters, ct).ConfigureAwait(false);
        }
    }

    private static ReadOnlyMemory<byte> SerializeRequest(long id, string method, Action<Utf8JsonWriter>? writeParams)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            json.WriteString("jsonrpc"u8, "2.0"u8);
            json.WriteNumber("id"u8, id);
            json.WriteString("method"u8, method);
            if (writeParams is not null)
            {
                json.WritePropertyName("params"u8);
                writeParams(json);
            }

            json.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    private static CancellationTokenSource CreateTimeoutTokenSource(TimeSpan timeout, CancellationToken callerCt)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        cts.CancelAfter(timeout);
        return cts;
    }

    private async ValueTask HandleInboundRequestAsync(
        JsonElement idElement,
        string method,
        JsonElement parameters,
        CancellationToken ct)
    {
        if (_requestHandler is null)
        {
            JsonRpcError missingError = new(MethodNotFoundCode, $"Method '{method}' is not supported.");
            await WriteErrorResponseAsync(idElement, missingError, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            ReadOnlyMemory<byte> resultJson = await _requestHandler
                .HandleRequestAsync(method, parameters, ct)
                .ConfigureAwait(false);

            await WriteResultResponseAsync(
                idElement,
                resultJson.IsEmpty ? s_nullJson : resultJson,
                ct).ConfigureAwait(false);
        }
        catch (JsonRpcException ex)
        {
            await WriteErrorResponseAsync(idElement, ex.Error, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            JsonRpcError internalError = new(InternalErrorCode, ex.Message);
            await WriteErrorResponseAsync(idElement, internalError, ct).ConfigureAwait(false);
        }
    }

    private void HandleInboundResponse(JsonElement idElement, JsonElement root)
    {
        if (!TryExtractRequestId(idElement, out long requestId))
        {
            return;
        }

        if (!TryRemovePending(requestId, out PendingRequest? pending))
        {
            return;
        }

        if (root.TryGetProperty("error"u8, out JsonElement errorElement) && errorElement.ValueKind == JsonValueKind.Object)
        {
            int code = errorElement.TryGetProperty("code"u8, out JsonElement codeElement)
                && codeElement.ValueKind == JsonValueKind.Number
                && codeElement.TryGetInt32(out int parsedCode)
                ? parsedCode
                : InternalErrorCode;
            string message = errorElement.TryGetProperty("message"u8, out JsonElement messageElement) && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? "Unknown JSON-RPC error."
                : "Unknown JSON-RPC error.";
            string? dataJson = errorElement.TryGetProperty("data"u8, out JsonElement dataElement)
                ? dataElement.GetRawText()
                : null;

            pending!.Completion.TrySetException(new JsonRpcException(new JsonRpcError(code, message, dataJson), pending.Method));
            return;
        }

        if (root.TryGetProperty("result"u8, out JsonElement resultElement))
        {
            pending!.Completion.TrySetResult(resultElement.Clone());
            return;
        }

        pending!.Completion.TrySetException(
            new AgentProtocolException($"JSON-RPC response for '{pending.Method}' contained neither 'result' nor 'error'."));
    }

    private async ValueTask WriteResultResponseAsync(JsonElement idElement, ReadOnlyMemory<byte> resultJson, CancellationToken ct)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            json.WriteString("jsonrpc"u8, "2.0"u8);
            json.WritePropertyName("id"u8);
            idElement.WriteTo(json);
            json.WritePropertyName("result"u8);
            json.WriteRawValue(resultJson.Span, skipInputValidation: false);
            json.WriteEndObject();
        }

        await WriteFrameAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    private async ValueTask WriteErrorResponseAsync(JsonElement idElement, JsonRpcError error, CancellationToken ct)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            json.WriteString("jsonrpc"u8, "2.0"u8);
            json.WritePropertyName("id"u8);
            idElement.WriteTo(json);
            json.WritePropertyName("error"u8);
            json.WriteStartObject();
            json.WriteNumber("code"u8, error.Code);
            json.WriteString("message"u8, error.Message);
            if (!string.IsNullOrWhiteSpace(error.DataJson))
            {
                json.WritePropertyName("data"u8);
                json.WriteRawValue(error.DataJson, skipInputValidation: false);
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        await WriteFrameAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    private async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool TryExtractRequestId(JsonElement idElement, out long id)
    {
        if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out id))
        {
            return true;
        }

        if (idElement.ValueKind == JsonValueKind.String
            && long.TryParse(idElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
        {
            return true;
        }

        id = 0;
        return false;
    }

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }

    private static JsonElement ParseStaticElement(ReadOnlySpan<byte> utf8)
    {
        using JsonDocument doc = JsonDocument.Parse(utf8.ToArray());
        return doc.RootElement.Clone();
    }

    private sealed record PendingRequest(string Method, TaskCompletionSource<JsonElement> Completion);
}
