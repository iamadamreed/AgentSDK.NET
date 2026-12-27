using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Execution;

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
    private const int InitialWriteBufferBytes = 4096;
    private const int MaxRetainedWriteBufferBytes = 64 * 1024;

    private static readonly JsonElement s_emptyObject = ParseStaticElement("{}"u8);
    private static readonly ReadOnlyMemory<byte> s_nullJson = "null"u8.ToArray();
    private static readonly SearchValues<byte> s_jsonWhitespace = SearchValues.Create(" \t\r\n"u8);

    private readonly ILineWriter _writer;
    private readonly IJsonRpcRequestHandler? _requestHandler;
    private readonly Func<string, JsonElement, CancellationToken, ValueTask>? _notificationHandler;
    private readonly int _maxPendingRequests;
    private readonly TimeSpan? _defaultRequestTimeout;
    private readonly ConcurrentDictionary<long, PendingRequest> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private PooledBufferWriter _writeBuffer = new(InitialWriteBufferBytes);
    private Utf8JsonWriter _jsonWriter;
    private long _nextId;
    private int _pendingCount;
    private int _disposed;

    /// <summary>Gets the number of outbound JSON-RPC requests currently awaiting a response.</summary>
    public int PendingRequestCount => Volatile.Read(ref _pendingCount);

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonRpcConnection"/> class.
    /// </summary>
    /// <param name="writer">The line writer used to transmit outbound JSON-RPC frames.</param>
    /// <param name="requestHandler">Optional handler invoked for inbound JSON-RPC requests.</param>
    /// <param name="notificationHandler">
    /// Optional callback invoked for inbound JSON-RPC notifications. The <see cref="JsonElement"/> passed to
    /// <paramref name="requestHandler"/> or <paramref name="notificationHandler"/> is only valid for the duration
    /// of the callback invocation; callers that retain it past callback return must call <see cref="JsonElement.Clone"/>.
    /// </param>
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
        if (defaultRequestTimeout is { } timeout && timeout <= TimeSpan.Zero)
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
        _jsonWriter = new Utf8JsonWriter(_writeBuffer);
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
#pragma warning disable RS0027 // Unshipped API: optional parameters remain on the convenience overload alongside SendRequestAsync<TState>.
    public Task<JsonElement> SendRequestAsync(
        string method,
        Action<Utf8JsonWriter>? writeParams = null,
        CancellationToken ct = default) =>
#pragma warning restore RS0027
        SendRequestAsync(
            method,
            writeParams,
            writeParams is null ? null : static (json, callback) => callback!(json),
            ct);

    /// <summary>
    /// Sends a JSON-RPC 2.0 request using a state-passing callback (avoiding closure allocations)
    /// and awaits the peer's cloned <c>result</c> element.
    /// </summary>
    /// <typeparam name="TState">Type of caller state passed to <paramref name="writeParams"/>.</typeparam>
    /// <param name="method">The RPC method name.</param>
    /// <param name="state">State forwarded to <paramref name="writeParams"/>.</param>
    /// <param name="writeParams">Optional callback writing the <c>params</c> value via <see cref="Utf8JsonWriter"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A cloned <see cref="JsonElement"/> containing the peer's <c>result</c> payload.</returns>
    public async Task<JsonElement> SendRequestAsync<TState>(
        string method,
        TState state,
        Action<Utf8JsonWriter, TState>? writeParams,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        PendingRequest pending = ReservePendingRequest(method);

        using CancellationTokenSource? timeoutCts = _defaultRequestTimeout is { } timeout
            ? CreateTimeoutTokenSource(timeout, ct)
            : null;
        CancellationToken effectiveCt = timeoutCts?.Token ?? ct;

        try
        {
            await SerializeAndWriteFrameAsync(
                (pending.Id, method, state, writeParams),
                static (json, s) =>
                {
                    json.WriteStartObject();
                    json.WriteString("jsonrpc"u8, "2.0"u8);
                    json.WriteNumber("id"u8, s.Id);
                    json.WriteString("method"u8, s.method);
                    if (s.writeParams is not null)
                    {
                        json.WritePropertyName("params"u8);
                        s.writeParams(json, s.state);
                    }

                    json.WriteEndObject();
                },
                effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            TryRemovePending(pending.Id, out _);
            throw new TimeoutException($"JSON-RPC request '{method}' timed out after {_defaultRequestTimeout}.", ex);
        }
        catch
        {
            TryRemovePending(pending.Id, out _);
            throw;
        }

        return await AwaitPendingResponseAsync(pending, timeoutCts, effectiveCt, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a JSON-RPC 2.0 notification (no response expected).
    /// </summary>
    /// <param name="method">The notification method name.</param>
    /// <param name="writeParams">Optional callback writing the <c>params</c> value via <see cref="Utf8JsonWriter"/>.</param>
    /// <param name="ct">Cancellation token.</param>
#pragma warning disable RS0027 // Unshipped API: optional parameters remain on the convenience overload alongside SendNotificationAsync<TState>.
    public ValueTask SendNotificationAsync(
        string method,
        Action<Utf8JsonWriter>? writeParams = null,
        CancellationToken ct = default) =>
#pragma warning restore RS0027
        SendNotificationAsync(
            method,
            writeParams,
            writeParams is null ? null : static (json, callback) => callback!(json),
            ct);

    /// <summary>
    /// Sends a JSON-RPC 2.0 notification using a state-passing callback (avoiding closure allocations).
    /// </summary>
    /// <typeparam name="TState">Type of caller state passed to <paramref name="writeParams"/>.</typeparam>
    /// <param name="method">The notification method name.</param>
    /// <param name="state">State forwarded to <paramref name="writeParams"/>.</param>
    /// <param name="writeParams">Optional callback writing the <c>params</c> value via <see cref="Utf8JsonWriter"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public ValueTask SendNotificationAsync<TState>(
        string method,
        TState state,
        Action<Utf8JsonWriter, TState>? writeParams,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        return SerializeAndWriteFrameAsync(
            (method, state, writeParams),
            static (json, s) =>
            {
                json.WriteStartObject();
                json.WriteString("jsonrpc"u8, "2.0"u8);
                json.WriteString("method"u8, s.method);
                if (s.writeParams is not null)
                {
                    json.WritePropertyName("params"u8);
                    s.writeParams(json, s.state);
                }

                json.WriteEndObject();
            },
            ct);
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
                pending!.TrySetException(exception);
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
        _jsonWriter.Dispose();
        _writeBuffer.Dispose();
        _writeLock.Dispose();
    }

    private PendingRequest ReservePendingRequest(string method)
    {
        if (Interlocked.Increment(ref _pendingCount) > _maxPendingRequests)
        {
            Interlocked.Decrement(ref _pendingCount);
            throw new AgentProtocolException(
                $"JSON-RPC connection reached maximum pending request limit of {_maxPendingRequests}.");
        }

        long id = Interlocked.Increment(ref _nextId);
        PendingRequest pending = new(this, id, method);
        if (!_pending.TryAdd(id, pending))
        {
            Interlocked.Decrement(ref _pendingCount);
            throw new InvalidOperationException($"Duplicate JSON-RPC request identifier '{id}'.");
        }

        return pending;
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
        PendingRequest pending,
        CancellationTokenSource? timeoutCts,
        CancellationToken effectiveCt,
        CancellationToken callerCt)
    {
        CancellationTokenRegistration registration = effectiveCt.UnsafeRegister(
            static (state, token) =>
            {
                PendingRequest request = (PendingRequest)state!;
                if (request.Connection.TryRemovePending(request.Id, out PendingRequest? removed))
                {
                    removed!.TrySetCanceled(token);
                }
            },
            pending);

        await using (registration.ConfigureAwait(false))
        {
            try
            {
                // PendingRequest TCS is created and completed within this JsonRpcConnection instance.
#pragma warning disable VSTHRD003
                return await pending.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException ex) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !callerCt.IsCancellationRequested)
            {
                throw new TimeoutException($"JSON-RPC request '{pending.Method}' timed out after {_defaultRequestTimeout}.", ex);
            }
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

        if (!hasId && _notificationHandler is null)
        {
            return;
        }

        string method = methodElement.GetString() ?? string.Empty;
        JsonElement parameters = root.TryGetProperty("params"u8, out JsonElement paramsElement)
            ? paramsElement
            : s_emptyObject;

        if (hasId)
        {
            await HandleInboundRequestAsync(idElement, method, parameters, ct).ConfigureAwait(false);
        }
        else
        {
            await _notificationHandler!(method, parameters, ct).ConfigureAwait(false);
        }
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

            pending!.TrySetException(new JsonRpcException(new JsonRpcError(code, message, dataJson), pending.Method));
            return;
        }

        if (root.TryGetProperty("result"u8, out JsonElement resultElement))
        {
            pending!.TrySetResult(resultElement.Clone());
            return;
        }

        pending!.TrySetException(
            new AgentProtocolException($"JSON-RPC response for '{pending.Method}' contained neither 'result' nor 'error'."));
    }

    private ValueTask WriteResultResponseAsync(JsonElement idElement, ReadOnlyMemory<byte> resultJson, CancellationToken ct) =>
        SerializeAndWriteFrameAsync(
            (idElement, resultJson),
            static (json, state) =>
            {
                json.WriteStartObject();
                json.WriteString("jsonrpc"u8, "2.0"u8);
                json.WritePropertyName("id"u8);
                state.idElement.WriteTo(json);
                json.WritePropertyName("result"u8);
                json.WriteRawValue(state.resultJson.Span, skipInputValidation: false);
                json.WriteEndObject();
            },
            ct);

    private ValueTask WriteErrorResponseAsync(JsonElement idElement, JsonRpcError error, CancellationToken ct) =>
        SerializeAndWriteFrameAsync(
            (idElement, error),
            static (json, state) =>
            {
                json.WriteStartObject();
                json.WriteString("jsonrpc"u8, "2.0"u8);
                json.WritePropertyName("id"u8);
                state.idElement.WriteTo(json);
                json.WritePropertyName("error"u8);
                json.WriteStartObject();
                json.WriteNumber("code"u8, state.error.Code);
                json.WriteString("message"u8, state.error.Message);
                if (!string.IsNullOrWhiteSpace(state.error.DataJson))
                {
                    json.WritePropertyName("data"u8);
                    json.WriteRawValue(state.error.DataJson, skipInputValidation: false);
                }

                json.WriteEndObject();
                json.WriteEndObject();
            },
            ct);

    private async ValueTask SerializeAndWriteFrameAsync<TState>(
        TState state,
        Action<Utf8JsonWriter, TState> writePayload,
        CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _writeBuffer.Clear();
            _jsonWriter.Reset(_writeBuffer);
            writePayload(_jsonWriter, state);
            // _jsonWriter targets an in-memory PooledBufferWriter; Flush performs zero I/O blocking.
#pragma warning disable VSTHRD103
            _jsonWriter.Flush();
#pragma warning restore VSTHRD103

            await _writer.WriteLineAsync(_writeBuffer.WrittenMemory, ct).ConfigureAwait(false);
        }
        finally
        {
            if (_writeBuffer.Capacity > MaxRetainedWriteBufferBytes)
            {
                _writeBuffer.Dispose();
                _writeBuffer = new PooledBufferWriter(InitialWriteBufferBytes);
                _jsonWriter.Reset(_writeBuffer);
            }
            else
            {
                _writeBuffer.Clear();
            }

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

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span) =>
        span.IndexOfAnyExcept(s_jsonWhitespace) < 0;

    private static JsonElement ParseStaticElement(ReadOnlySpan<byte> utf8)
    {
        Utf8JsonReader reader = new(utf8);
        return JsonElement.ParseValue(ref reader);
    }

    private sealed class PendingRequest : TaskCompletionSource<JsonElement>
    {
        internal PendingRequest(JsonRpcConnection connection, long id, string method)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            Connection = connection;
            Id = id;
            Method = method;
        }

        internal JsonRpcConnection Connection { get; }

        internal long Id { get; }

        internal string Method { get; }
    }
}
