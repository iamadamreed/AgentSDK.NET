using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
using AgentSdk.Session;
using NATS.Client.Core;

namespace AgentSdk.Nats.Client;

/// <summary>
/// Distributed <see cref="IAgentSession"/> handle communicating with a remote worker over Core NATS
/// Request/Reply RPC, JetStream journal replay, and live client fanout subscriptions.
/// </summary>
public sealed class NatsAgentSession : IAgentSession
{
    private static readonly AgentCapabilities DefaultCapabilities = new(
        SupportsResume: true,
        SupportsFork: true,
        SupportsStructuredOutput: true,
        SupportsImages: true,
        SupportsAudio: false,
        SupportsReasoningEffort: true,
        SupportsHttpMcp: true,
        SupportsStdioMcp: true,
        SupportsWarmMultiTurn: true);

    private const int MaxSeenLiveMsgIds = 512;

    private readonly INatsConnection _connection;
    private readonly SubjectRegistry _subjects;
    private readonly NatsSessionJournal _journal;
    private readonly IAgentSerializer _serializer;
    private readonly string _clientId;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _rpcTimeout;
    private readonly ulong _defaultAfterSequence;
    private readonly Lock _liveDedupGate = new();
    private readonly HashSet<string> _seenLiveMsgIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenLiveMsgIdOrder = new();

    private SessionSnapshot _currentSnapshot;
    private ulong _lastLiveSequence;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsAgentSession"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="subjects">Subject naming registry.</param>
    /// <param name="journal">Durable JetStream session journal.</param>
    /// <param name="serializer">Wire serializer for RPC and live envelopes.</param>
    /// <param name="initialSnapshot">Initial session snapshot.</param>
    /// <param name="clientId">Client identifier receiving volatile live deltas.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="rpcTimeout">Optional Core NATS RPC timeout; defaults to 30 seconds.</param>
    /// <param name="defaultAfterSequence">Initial journal cursor used when <see cref="WatchEventsAsync"/> is called with <c>0</c>.</param>
    /// <param name="capabilities">Optional negotiated harness capabilities.</param>
    public NatsAgentSession(
        INatsConnection connection,
        SubjectRegistry subjects,
        NatsSessionJournal journal,
        IAgentSerializer serializer,
        SessionSnapshot initialSnapshot,
        string clientId,
        TimeProvider? timeProvider = null,
        TimeSpan? rpcTimeout = null,
        ulong defaultAfterSequence = 0,
        AgentCapabilities? capabilities = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(initialSnapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        _connection = connection;
        _subjects = subjects;
        _journal = journal;
        _serializer = serializer;
        _currentSnapshot = initialSnapshot;
        _lastLiveSequence = initialSnapshot.LastSequence;
        _clientId = clientId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _rpcTimeout = rpcTimeout ?? TimeSpan.FromSeconds(30);
        _defaultAfterSequence = defaultAfterSequence;
        Capabilities = capabilities ?? DefaultCapabilities;
    }

    /// <inheritdoc />
    public SessionId Id => _currentSnapshot.SessionId;

    /// <inheritdoc />
    public AgentProviderId Provider => _currentSnapshot.Provider;

    /// <inheritdoc />
    public AgentCapabilities Capabilities { get; }

    /// <inheritdoc />
    public SessionSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    /// <inheritdoc />
    public async Task<TurnResult> SendAsync(
        PromptInput prompt,
        SendOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        NatsSessionSendRequest request = new(
            PromptText: prompt.CombinedText,
            ClientId: _clientId,
            PromptKey: options?.IdempotencyKey,
            SenderId: options?.SenderId,
            HopCount: options?.HopCount ?? 0);

        TimeSpan timeout = options?.Timeout ?? _rpcTimeout;
        NatsSessionSendResponse response = await RequestAsync<NatsSessionSendRequest, NatsSessionSendResponse>(
            _subjects.SessionOperationSubject(Id, "send"),
            request,
            timeout,
            ct).ConfigureAwait(false);

        if (response.Error is not null)
        {
            throw NatsAgentClient.MapRpcError(response.Error, Id);
        }

        if (response.Result is null)
        {
            throw new FabricUnavailableException($"Worker returned an empty send response for session '{Id}'.");
        }

        if (response.Snapshot is not null)
        {
            ApplySnapshotIfPresent(response.Snapshot);
        }
        else
        {
            await RefreshSnapshotBestEffortAsync(ct).ConfigureAwait(false);
        }

        return response.Result;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> StreamTurnAsync(
        PromptInput prompt,
        SendOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        ulong cursor = CurrentSnapshot.LastSequence;
        INatsSub<byte[]> liveSub = await _connection
            .SubscribeCoreAsync(
                _subjects.ClientLiveSubject(_clientId),
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: ct)
            .ConfigureAwait(false);

        await using (liveSub.ConfigureAwait(false))
        {
            Task<TurnResult> sendTask = SendAsync(prompt, options, ct);
            using CancellationTokenSource stopLiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ = CancelWhenCompletedAsync(sendTask, stopLiveCts);

            await foreach (AgentEvent liveEvent in ReadLiveEventsAsync(liveSub, stopLiveCts.Token).ConfigureAwait(false))
            {
                cursor = ApplyAndAdvanceCursor(liveEvent, cursor);
                yield return liveEvent;
            }

            _ = await sendTask.ConfigureAwait(false);

            const int pageSize = 1000;
            while (true)
            {
                IReadOnlyList<AgentEvent> durableTail = await _journal
                    .ReadRangeAsync(Id, afterSequence: cursor, maxCount: pageSize, ct)
                    .ConfigureAwait(false);
                if (durableTail.Count == 0)
                {
                    break;
                }

                ulong previousCursor = cursor;
                foreach (AgentEvent evt in durableTail)
                {
                    cursor = ApplyAndAdvanceCursor(evt, cursor);
                    yield return evt;
                }

                if (durableTail.Count < pageSize || cursor <= previousCursor)
                {
                    break;
                }
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> WatchEventsAsync(
        ulong afterSequence = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        ulong effectiveAfter = afterSequence == 0 ? _defaultAfterSequence : afterSequence;
        Channel<AgentEvent> channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        INatsSub<byte[]> liveSub = await _connection
            .SubscribeCoreAsync(
                _subjects.ClientLiveSubject(_clientId),
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: ct)
            .ConfigureAwait(false);

        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task journalPump = PumpJournalAsync(effectiveAfter, channel.Writer, linkedCts.Token);
        Task livePump = PumpLiveAsync(liveSub, channel.Writer, linkedCts.Token);

        try
        {
            await foreach (AgentEvent evt in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                _ = ApplyAndAdvanceCursor(evt, CurrentSnapshot.LastSequence);
                yield return evt;
            }
        }
        finally
        {
            await linkedCts.CancelAsync().ConfigureAwait(false);
            await liveSub.DisposeAsync().ConfigureAwait(false);
            await AwaitSuppressedAsync(journalPump).ConfigureAwait(false);
            await AwaitSuppressedAsync(livePump).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task InterruptAsync(CancellationToken ct = default)
    {
        NatsSessionControlResponse response = await SendControlAsync(
            "control",
            new NatsSessionControlRequest("interrupt"),
            ct).ConfigureAwait(false);
        ApplySnapshotIfPresent(response.Snapshot);
    }

    /// <inheritdoc />
    public async Task ResolveInteractionAsync(
        InteractionResolution resolution,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        NatsSessionControlResponse response = await SendControlAsync(
            "control",
            new NatsSessionControlRequest("resolve", Resolution: resolution),
            ct).ConfigureAwait(false);
        ApplySnapshotIfPresent(response.Snapshot);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> ForkAsync(
        SessionForkOptions? options = null,
        CancellationToken ct = default)
    {
        SessionForkOptionsDto forkDto = new(
            ChildSessionId: options?.ChildSessionId?.Value,
            AccountId: options?.AccountId?.Value,
            Reason: options?.BranchName);

        NatsSessionControlResponse response = await SendControlAsync(
            "fork",
            new NatsSessionControlRequest("fork", Fork: forkDto),
            ct).ConfigureAwait(false);

        if (response.Snapshot is null)
        {
            throw new FabricUnavailableException($"Worker did not return a child snapshot when forking session '{Id}'.");
        }

        string childClientId = Guid.NewGuid().ToString("N")[..12];
        return new NatsAgentSession(
            _connection,
            _subjects,
            _journal,
            _serializer,
            response.Snapshot,
            childClientId,
            _timeProvider,
            _rpcTimeout,
            defaultAfterSequence: 0,
            Capabilities);
    }

    /// <inheritdoc />
    public async Task SleepAsync(CancellationToken ct = default)
    {
        NatsSessionControlResponse response = await SendControlAsync(
            "control",
            new NatsSessionControlRequest("sleep"),
            ct).ConfigureAwait(false);
        ApplySnapshotIfPresent(response.Snapshot);
    }

    /// <inheritdoc />
    public async Task WarmAsync(CancellationToken ct = default)
    {
        NatsSessionControlResponse response = await SendControlAsync(
            "control",
            new NatsSessionControlRequest("warm"),
            ct).ConfigureAwait(false);
        ApplySnapshotIfPresent(response.Snapshot);
    }

    /// <inheritdoc />
    public async Task CloseAsync(
        SessionCloseReason reason = SessionCloseReason.Completed,
        CancellationToken ct = default)
    {
        NatsSessionControlResponse response = await SendControlAsync(
            "close",
            new NatsSessionControlRequest("close", Reason: reason.ToString()),
            ct).ConfigureAwait(false);
        ApplySnapshotIfPresent(response.Snapshot);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private async Task<NatsSessionControlResponse> SendControlAsync(
        string operation,
        NatsSessionControlRequest request,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        NatsSessionControlResponse response = await RequestAsync<NatsSessionControlRequest, NatsSessionControlResponse>(
            _subjects.SessionOperationSubject(Id, operation),
            request,
            _rpcTimeout,
            ct).ConfigureAwait(false);

        if (response.Error is not null)
        {
            throw NatsAgentClient.MapRpcError(response.Error, Id);
        }

        if (!response.Ok)
        {
            throw new AgentSdkException(
                AgentErrorCode.Unknown,
                isTransient: false,
                $"Control operation '{operation}' failed for session '{Id}'.");
        }

        return response;
    }

    private async Task RefreshSnapshotBestEffortAsync(CancellationToken ct)
    {
        try
        {
            NatsSessionSnapshotResponse response = await RequestAsync<byte[], NatsSessionSnapshotResponse>(
                _subjects.SessionOperationSubject(Id, "snapshot"),
                [],
                _rpcTimeout,
                ct).ConfigureAwait(false);
            if (response.Error is null)
            {
                ApplySnapshotIfPresent(response.Snapshot);
            }
        }
        catch (Exception)
        {
            // Snapshot refresh is opportunistic; callers can always query WatchEventsAsync.
        }
    }

    private async Task<TResponse> RequestAsync<TRequest, TResponse>(
        string subject,
        TRequest payload,
        TimeSpan timeout,
        CancellationToken ct)
    {
        NatsHeaders headers = NatsContentHeaders.Create(_serializer);
        NatsTracePropagator.InjectCurrent(headers);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            NatsMsg<TResponse> reply = payload is byte[] rawBytes
                ? await _connection
                    .RequestAsync(
                        subject,
                        rawBytes,
                        headers,
                        requestSerializer: NatsRawSerializer<byte[]>.Default,
                        replySerializer: AgentNatsSerializer<TResponse>.GetOrCreate(_serializer),
                        cancellationToken: timeoutCts.Token)
                    .ConfigureAwait(false)
                : await _connection
                    .RequestAsync(
                        subject,
                        payload,
                        headers,
                        requestSerializer: AgentNatsSerializer<TRequest>.GetOrCreate(_serializer),
                        replySerializer: AgentNatsSerializer<TResponse>.GetOrCreate(_serializer),
                        cancellationToken: timeoutCts.Token)
                    .ConfigureAwait(false);

            if (reply.Data is null)
            {
                throw new FabricUnavailableException($"Received empty RPC reply from '{subject}'.");
            }

            return reply.Data;
        }
        catch (NatsNoRespondersException ex)
        {
            throw new FabricUnavailableException($"No worker responded on '{subject}'.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new FabricUnavailableException($"RPC request to '{subject}' timed out after {timeout}.", ex);
        }
    }

    private async IAsyncEnumerable<AgentEvent> ReadLiveEventsAsync(
        INatsSub<byte[]> sub,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (NatsMsg<byte[]> msg in ReadMessagesSafeAsync(sub, ct).ConfigureAwait(false))
        {
            if (TryDecodeLiveEvent(msg, out AgentEvent? evt) && evt is not null)
            {
                yield return evt;
            }
        }
    }

    private static async IAsyncEnumerable<NatsMsg<byte[]>> ReadMessagesSafeAsync(
        INatsSub<byte[]> sub,
        [EnumeratorCancellation] CancellationToken ct)
    {
        IAsyncEnumerator<NatsMsg<byte[]>> enumerator = sub.Msgs.ReadAllAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                if (!moved)
                {
                    yield break;
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task PumpJournalAsync(ulong afterSequence, ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        try
        {
            await foreach (AgentEvent evt in _journal.WatchAsync(Id, afterSequence, ct).ConfigureAwait(false))
            {
                await writer.WriteAsync(evt, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task PumpLiveAsync(INatsSub<byte[]> sub, ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        try
        {
            await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (TryDecodeLiveEvent(msg, out AgentEvent? evt) && evt is not null)
                {
                    await writer.WriteAsync(evt, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
    }

    private bool TryDecodeLiveEvent(NatsMsg<byte[]> msg, out AgentEvent? evt)
    {
        evt = null;
        if (msg.Data is not { Length: > 0 } raw)
        {
            return false;
        }

        ReadOnlySpan<byte> eventPayload;
        if (msg.Headers is not null
            && msg.Headers.TryGetLastValue("X-AgentSdk-Session-Id", out string? headerSessionId)
            && !string.IsNullOrEmpty(headerSessionId))
        {
            if (!string.Equals(headerSessionId, Id.Value, StringComparison.Ordinal))
            {
                return false;
            }

            eventPayload = raw;
        }
        else
        {
            NatsClientLiveEnvelope envelope = _serializer.Deserialize<NatsClientLiveEnvelope>(raw);
            if (!string.Equals(envelope.SessionId, Id.Value, StringComparison.Ordinal)
                || envelope.Payload.Length == 0)
            {
                return false;
            }

            eventPayload = envelope.Payload;
        }

        string? msgId = null;
        if (msg.Headers is not null
            && msg.Headers.TryGetLastValue(NatsContentHeaders.MessageId, out string? headerMsgId)
            && !string.IsNullOrWhiteSpace(headerMsgId))
        {
            msgId = headerMsgId;
            if (IsDuplicateLiveMsgId(msgId))
            {
                return false;
            }
        }

        AgentEvent decoded = _serializer.Deserialize<AgentEvent>(eventPayload);
        if (decoded.Sequence > 0 && !TryAdvanceLiveSequence(decoded.Sequence))
        {
            return false;
        }

        if (msgId is not null)
        {
            RecordLiveMsgId(msgId);
        }

        evt = decoded;
        return true;
    }

    private bool TryAdvanceLiveSequence(ulong sequence)
    {
        while (true)
        {
            ulong current = Volatile.Read(ref _lastLiveSequence);
            if (sequence <= current)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _lastLiveSequence, sequence, current) == current)
            {
                return true;
            }
        }
    }

    private bool IsDuplicateLiveMsgId(string msgId)
    {
        using (_liveDedupGate.EnterScope())
        {
            return _seenLiveMsgIds.Contains(msgId);
        }
    }

    private void RecordLiveMsgId(string msgId)
    {
        using (_liveDedupGate.EnterScope())
        {
            if (!_seenLiveMsgIds.Add(msgId))
            {
                return;
            }

            _seenLiveMsgIdOrder.Enqueue(msgId);
            while (_seenLiveMsgIdOrder.Count > MaxSeenLiveMsgIds)
            {
                string evicted = _seenLiveMsgIdOrder.Dequeue();
                _seenLiveMsgIds.Remove(evicted);
            }
        }
    }

    private ulong ApplyAndAdvanceCursor(AgentEvent evt, ulong cursor)
    {
        SessionSnapshot current = Volatile.Read(ref _currentSnapshot);
        SessionSnapshot updated = SessionFold.Apply(current, evt);
        Volatile.Write(ref _currentSnapshot, updated);
        return evt.Sequence > cursor ? evt.Sequence : cursor;
    }

    private void ApplySnapshotIfPresent(SessionSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            Volatile.Write(ref _currentSnapshot, snapshot);
        }
    }

    private static async Task CancelWhenCompletedAsync(Task task, CancellationTokenSource cts)
    {
        try
        {
#pragma warning disable VSTHRD003 // Coordinating teardown of sibling pump task started in WatchEventsAsync.
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (Exception)
        {
            // Caller awaits task directly and observes any exception.
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task AwaitSuppressedAsync(Task task)
    {
        try
        {
#pragma warning disable VSTHRD003 // Awaiting background pump shutdown inside WatchEventsAsync.
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (Exception)
        {
            // Background pump shutdown errors are suppressed during cleanup.
        }
    }
}
