using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Client-side handle attached to a running <see cref="HolderServer"/> over same-user IPC
/// (Unix domain socket or Windows named pipe), supporting replay, lease renewal, and safe detachment.
/// </summary>
public sealed class HolderProcessHandle : ISupervisedProcessHandle
{
    private static readonly TimeSpan s_renewResponseTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_drainWait = TimeSpan.FromSeconds(2);

    private readonly Stream _stream;
    private readonly PipeReader _reader;
    private readonly ProcessSupervisionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readerCts = new();
    private readonly TaskCompletionSource<ProcessExitInfo> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<TimestampedLine> _stdoutChannel;
    private readonly Channel<TimestampedLine> _stderrLineChannel;
    private readonly Channel<string> _stderrTextChannel;
    private readonly Lock _leaseGate = new();
    private readonly Lock _renewGate = new();
    private readonly Queue<TaskCompletionSource<DateTimeOffset>> _pendingRenews = new();
    private readonly ITimer? _renewTimer;
    private readonly Task _readerTask;

    private DateTimeOffset _leaseExpiresAtUtc;
    private long _lastIoActivityTicks = -1;
    private int _renewing;
    private int _exited;
    private int _detached;
    private int _disposed;

    internal HolderProcessHandle(
        Stream stream,
        PipeReader reader,
        ProcessIdentity identity,
        DateTimeOffset leaseExpiresAtUtc,
        ProcessSupervisionOptions options,
        TimeProvider timeProvider)
    {
        _stream = stream;
        _reader = reader;
        Identity = identity;
        _leaseExpiresAtUtc = leaseExpiresAtUtc;
        _options = options;
        _timeProvider = timeProvider;

        // Unbounded so slow stdout consumers never head-of-line block lease_renewed or exit frames on the shared IPC stream.
        _stdoutChannel = Channel.CreateUnbounded<TimestampedLine>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _stderrLineChannel = Channel.CreateBounded<TimestampedLine>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _stderrTextChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _readerTask = BackgroundTaskRunner.RunDetached(PumpIncomingAsync);
        if (_options.LeaseRenewInterval > TimeSpan.Zero)
        {
            _renewTimer = BackgroundTaskRunner.CreateDetachedTimer(
                _timeProvider,
                static state => ((HolderProcessHandle)state!).TriggerBackgroundRenew(),
                this,
                _options.LeaseRenewInterval,
                _options.LeaseRenewInterval);
        }
    }

    /// <inheritdoc />
    public int ProcessId => (int)Identity.ProcessId;

    /// <inheritdoc />
    public ProcessIdentity Identity { get; }

    /// <inheritdoc />
    public DateTimeOffset LeaseExpiresAtUtc
    {
        get
        {
            lock (_leaseGate)
            {
                return _leaseExpiresAtUtc;
            }
        }
    }

    /// <inheritdoc />
    public DateTimeOffset? LastIoActivityUtc
    {
        get
        {
            long ticks = Volatile.Read(ref _lastIoActivityTicks);
            return ticks >= 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    /// <inheritdoc />
    public async ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
    {
        ThrowIfUnavailable();
        HolderIpcCommand command = new()
        {
            Type = "stdin",
            PayloadBase64 = Convert.ToBase64String(line.Span),
        };
        await SendCommandAsync(command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TimestampedLine> ReadLinesAsync(
        ulong afterLine = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ulong lastYielded = afterLine;
        await foreach (TimestampedLine line in _stdoutChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (line.LineNumber > lastYielded)
            {
                lastYielded = line.LineNumber;
                yield return line;
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> ReadStderrAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (string line in _stderrTextChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TimestampedLine> ReadStderrLinesAsync(
        ulong afterLine = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ulong lastYielded = afterLine;
        await foreach (TimestampedLine line in _stderrLineChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (line.LineNumber > lastYielded)
            {
                lastYielded = line.LineNumber;
                yield return line;
            }
        }
    }

    /// <inheritdoc />
    public async Task SignalAsync(ProcessSignal signal, CancellationToken ct = default)
    {
        ThrowIfUnavailable();
        HolderIpcCommand command = new() { Type = "signal", Signal = signal };
        await SendCommandAsync(command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default)
    {
        return _exitTcs.Task.WaitAsync(ct);
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset> RenewLeaseAsync(TimeSpan? extension = null, CancellationToken ct = default)
    {
        ThrowIfUnavailable();
        TimeSpan effective = extension is { TotalMilliseconds: > 0 } ext
            ? ext
            : _options.ParentLeaseTtl;
        long extensionMs = Math.Max(1L, (long)effective.TotalMilliseconds);

        TaskCompletionSource<DateTimeOffset> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_renewGate)
        {
            _pendingRenews.Enqueue(waiter);
        }

        try
        {
            await SendCommandAsync(new HolderIpcCommand { Type = "renew_lease", ExtensionMs = extensionMs }, ct)
                .ConfigureAwait(false);
            return await waiter.Task.WaitAsync(s_renewResponseTimeout, _timeProvider, ct).ConfigureAwait(false);
        }
        catch
        {
            _ = waiter.TrySetCanceled(ct);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task DetachAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _detached, 1) != 0)
        {
            return;
        }

        _renewTimer?.Dispose();
        try
        {
            await SendCommandAsync(new HolderIpcCommand { Type = "detach" }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort detach notification.
        }

        await TeardownClientConnectionAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _renewTimer?.Dispose();
        if (Volatile.Read(ref _detached) == 0 && Volatile.Read(ref _exited) == 0)
        {
            await TryTerminateChildBeforeCloseAsync().ConfigureAwait(false);
        }

        await TeardownClientConnectionAsync().ConfigureAwait(false);
        _readerCts.Dispose();
        _writeLock.Dispose();
    }

    private async Task TryTerminateChildBeforeCloseAsync()
    {
        try
        {
            await SendCommandAsync(
                new HolderIpcCommand { Type = "signal", Signal = ProcessSignal.Terminate },
                CancellationToken.None).ConfigureAwait(false);
#pragma warning disable VSTHRD003
            await ((Task)_exitTcs.Task.WaitAsync(s_drainWait)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore VSTHRD003
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Holder may already have exited.
        }
    }

    private async Task TeardownClientConnectionAsync()
    {
        await _readerCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Already closed.
        }

#pragma warning disable VSTHRD003
        await _readerTask.WaitAsync(s_drainWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore VSTHRD003
        await _reader.CompleteAsync().ConfigureAwait(false);
        FailPendingRenews(new ObjectDisposedException(nameof(HolderProcessHandle)));
        CompleteChannels();
    }

    private async Task PumpIncomingAsync()
    {
        try
        {
            while (!_readerCts.IsCancellationRequested)
            {
                HolderIpcMessage? message = await HolderIpcTransport
                    .ReadJsonLineAsync(_reader, HolderJsonContext.Default.HolderIpcMessage, _readerCts.Token)
                    .ConfigureAwait(false);
                if (message is null)
                {
                    break;
                }

                DispatchMessage(message);
            }
        }
        catch (OperationCanceledException) when (_readerCts.IsCancellationRequested)
        {
            // Expected on detach or dispose.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Text.Json.JsonException)
        {
            // IPC stream severed.
        }
        finally
        {
            HandleStreamEnded();
        }
    }

    private void DispatchMessage(HolderIpcMessage message)
    {
        switch (message.Type)
        {
            case "stdout":
                HandleStdoutMessage(message);
                break;

            case "stderr":
                HandleStderrMessage(message);
                break;

            case "exit":
                HandleExitMessage(message);
                break;

            case "lease_renewed":
                HandleLeaseRenewedMessage(message);
                break;
        }
    }

    private void HandleStdoutMessage(HolderIpcMessage message)
    {
        byte[] payload = string.IsNullOrEmpty(message.PayloadBase64)
            ? []
            : Convert.FromBase64String(message.PayloadBase64);
        DateTimeOffset readAt = message.TimestampUtcTicks is { } ticks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : _timeProvider.GetUtcNow();
        Interlocked.Exchange(ref _lastIoActivityTicks, _timeProvider.GetUtcNow().UtcTicks);

        _ = _stdoutChannel.Writer.TryWrite(new TimestampedLine(message.LineNumber ?? 0, readAt, payload));
    }

    private void HandleStderrMessage(HolderIpcMessage message)
    {
        byte[] payload = string.IsNullOrEmpty(message.PayloadBase64)
            ? []
            : Convert.FromBase64String(message.PayloadBase64);
        DateTimeOffset readAt = message.TimestampUtcTicks is { } ticks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : _timeProvider.GetUtcNow();
        Interlocked.Exchange(ref _lastIoActivityTicks, _timeProvider.GetUtcNow().UtcTicks);

        _ = _stderrLineChannel.Writer.TryWrite(new TimestampedLine(message.LineNumber ?? 0, readAt, payload));
        _ = _stderrTextChannel.Writer.TryWrite(Encoding.UTF8.GetString(payload));
    }

    private void HandleExitMessage(HolderIpcMessage message)
    {
        Interlocked.Exchange(ref _exited, 1);
        _renewTimer?.Dispose();
        ProcessExitInfo exitInfo = message.ExitInfo ?? new ProcessExitInfo(null, ProcessExitReason.HolderLost, string.Empty)
        {
            ExitedAtUtc = _timeProvider.GetUtcNow(),
        };
        _ = _exitTcs.TrySetResult(exitInfo);
        CompleteChannels();
    }

    private void HandleLeaseRenewedMessage(HolderIpcMessage message)
    {
        DateTimeOffset expiresAt = message.LeaseExpiresAtUtc ?? LeaseExpiresAtUtc;
        lock (_leaseGate)
        {
            if (expiresAt > _leaseExpiresAtUtc)
            {
                _leaseExpiresAtUtc = expiresAt;
            }
        }

        TaskCompletionSource<DateTimeOffset>? waiter = null;
        lock (_renewGate)
        {
            while (_pendingRenews.Count > 0)
            {
                TaskCompletionSource<DateTimeOffset> candidate = _pendingRenews.Dequeue();
                if (!candidate.Task.IsCompleted)
                {
                    waiter = candidate;
                    break;
                }
            }
        }

        _ = waiter?.TrySetResult(LeaseExpiresAtUtc);
    }

    private void HandleStreamEnded()
    {
        _renewTimer?.Dispose();
        FailPendingRenews(new IOException("Holder IPC connection closed."));
        CompleteChannels();

        if (Volatile.Read(ref _detached) == 0 && Volatile.Read(ref _exited) == 0)
        {
            ProcessExitInfo lostInfo = new(null, ProcessExitReason.HolderLost, "Holder IPC connection closed unexpectedly.")
            {
                ExitedAtUtc = _timeProvider.GetUtcNow(),
            };
            _ = _exitTcs.TrySetResult(lostInfo);
        }
    }

    private void TriggerBackgroundRenew()
    {
        if (Volatile.Read(ref _detached) != 0 || Volatile.Read(ref _exited) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _renewing, 1, 0) != 0)
        {
            return;
        }

        _ = RenewLeaseBestEffortAsync();
    }

    private async Task RenewLeaseBestEffortAsync()
    {
        try
        {
            _ = await RenewLeaseAsync(ct: _readerCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or TimeoutException)
        {
            // Best-effort periodic renewal.
        }
        finally
        {
            Interlocked.Exchange(ref _renewing, 0);
        }
    }

    private Task SendCommandAsync(HolderIpcCommand command, CancellationToken ct)
    {
        return HolderIpcTransport.WriteJsonLineAsync(
            _stream,
            command,
            HolderJsonContext.Default.HolderIpcCommand,
            _writeLock,
            ct);
    }

    private void FailPendingRenews(Exception exception)
    {
        lock (_renewGate)
        {
            while (_pendingRenews.Count > 0)
            {
                _ = _pendingRenews.Dequeue().TrySetException(exception);
            }
        }
    }

    private void CompleteChannels()
    {
        _ = _stdoutChannel.Writer.TryComplete();
        _ = _stderrLineChannel.Writer.TryComplete();
        _ = _stderrTextChannel.Writer.TryComplete();
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _detached) != 0)
        {
            throw new InvalidOperationException("Cannot perform operation on a detached HolderProcessHandle.");
        }
    }
}
