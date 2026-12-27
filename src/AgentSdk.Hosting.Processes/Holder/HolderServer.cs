using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Execution;
using Microsoft.Extensions.Logging;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Supervises a single child process behind a CRC-32 frame journal, same-user IPC endpoint
/// (Unix domain socket or Windows current-user named pipe), and dead-man parent lease timer.
/// </summary>
public sealed partial class HolderServer : IAsyncDisposable
{
    internal const string MetadataFileName = "holder-meta.json";
    internal const string LaunchSpecFileName = "holder-spec.json";
    internal const string JournalFileName = "journal.agjf";
    internal const string LockFileName = "holder.lock";

    private const int DefaultStdoutDrainMs = 1500;
    private const int MaxConcurrentClients = 16;
    private static readonly TimeSpan s_minTimerInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_maxTimerInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_drainWait = TimeSpan.FromSeconds(2);

    private readonly string _stateDirectory;
    private readonly ProcessLaunchRequest _request;
    private readonly ProcessSupervisionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<HolderServer>? _logger;
    private readonly CancellationTokenSource _serverCts = new();
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly ConcurrentDictionary<Task, byte> _activeClients = new();
    private readonly TaskCompletionSource _completionTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _leaseGate = new();
    private readonly Lock _clientGate = new();
    private readonly TimeSpan _parentLeaseTtl;

    private FileStream? _lockFile;
    private HolderFrameJournal? _journal;
    private LocalProcessHost? _localHost;
    private IProcessHandle? _childHandle;
    private HolderIpcListener? _ipcListener;
    private ITimer? _leaseTimer;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private Task? _exitTask;
    private Task? _acceptTask;
    private ClientSession? _activeClient;
    private DateTimeOffset _leaseExpiresAtUtc;
    private ulong _stderrLineCounter;
    private string? _socketOrPipePath;
    private string? _journalPath;
    private string? _metadataPath;
    private string? _secretsDirectory;
    private ProcessIdentity _childIdentity;
    private long _holderStartTimeUtcTicks;
    private int _started;
    private int _leaseExpired;
    private int _exited;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="HolderServer"/> class.
    /// </summary>
    /// <param name="stateDirectory">Owner-only directory holding metadata, journal, lock, and socket state.</param>
    /// <param name="request">Child process launch request supervised by this holder.</param>
    /// <param name="options">Optional supervision settings overriding defaults.</param>
    /// <param name="timeProvider">Optional clock used for lease TTL and frame timestamps.</param>
    /// <param name="logger">Optional logger for lifecycle diagnostics.</param>
    public HolderServer(
        string stateDirectory,
        ProcessLaunchRequest request,
        ProcessSupervisionOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<HolderServer>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        ArgumentNullException.ThrowIfNull(request);

        _stateDirectory = Path.GetFullPath(stateDirectory);
        _request = request;
        _options = options ?? new ProcessSupervisionOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _parentLeaseTtl = _options.ParentLeaseTtl > TimeSpan.Zero
            ? _options.ParentLeaseTtl
            : TimeSpan.FromSeconds(45);
    }

    /// <summary>Gets the stable OS-level identity of the supervised child process.</summary>
    public ProcessIdentity ChildIdentity => _childIdentity;

    /// <summary>Gets the Unix domain socket path or Windows named pipe name exposed by this holder.</summary>
    public string SocketOrPipePath => _socketOrPipePath ?? string.Empty;

    /// <summary>Gets the path to the CRC-32 frame journal file.</summary>
    public string JournalPath => _journalPath ?? string.Empty;

    /// <summary>Gets the UTC timestamp when the current parent supervision lease expires.</summary>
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

    /// <summary>
    /// Starts the supervised child process, initializes the journal and IPC endpoint,
    /// publishes metadata atomically, and begins enforcing the parent lease timer.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("HolderServer has already been started.");
        }

        try
        {
            await StartCoreAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Waits until the supervised child exits and the holder finishes persisting terminal state.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task WaitForCompletionAsync(CancellationToken ct = default)
    {
        return _completionTcs.Task.WaitAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _leaseTimer?.Dispose();
        await _serverCts.CancelAsync().ConfigureAwait(false);
        DisposeListener();
        DisconnectActiveClient();

        await TerminateChildIfRunningAsync().ConfigureAwait(false);
        bool allClientsDrained = await AwaitBackgroundTasksAsync().ConfigureAwait(false);

        if (_childHandle is not null)
        {
            await _childHandle.DisposeAsync().ConfigureAwait(false);
        }

        if (!OperatingSystem.IsWindows())
        {
            SecureFileOperations.TryDeleteFile(_socketOrPipePath);
        }

        _journal?.Dispose();
        if (_lockFile is not null)
        {
            await _lockFile.DisposeAsync().ConfigureAwait(false);
        }

        if (allClientsDrained)
        {
            _clientSlots.Dispose();
        }

        _serverCts.Dispose();
        _dispatchGate.Dispose();
        _ = _completionTcs.TrySetResult();
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        SecureFileOperations.CreateRestrictedDirectory(_stateDirectory);
        string lockPath = Path.Combine(_stateDirectory, LockFileName);
        _lockFile = SecureFileOperations.TryAcquireLockFile(lockPath)
            ?? throw new IOException($"Unable to acquire holder lock file '{lockPath}'.");

        _journalPath = Path.Combine(_stateDirectory, JournalFileName);
        _metadataPath = Path.Combine(_stateDirectory, MetadataFileName);
        _journal = HolderFrameJournal.OpenOrRecover(_journalPath, _options.MaxJournalBytes);
        _stderrLineCounter = _journal.LastStderrLine;

        _secretsDirectory = ResolveSecretsDirectory(_request.Plan);
        _localHost = new LocalProcessHost(_timeProvider);
        _childHandle = await _localHost.LaunchAsync(_request, ct).ConfigureAwait(false);

        _holderStartTimeUtcTicks = ProcessIdentityInspector.TryInspect(Environment.ProcessId)?.StartTimeUtcTicks
            ?? _timeProvider.GetUtcNow().UtcTicks;
        _childIdentity = ProcessIdentityInspector.TryInspect(_childHandle.ProcessId, Environment.ProcessId)
            ?? new ProcessIdentity(_childHandle.ProcessId, _timeProvider.GetUtcNow().UtcTicks, Environment.ProcessId);

        _socketOrPipePath = OperatingSystem.IsWindows()
            ? HolderIpcPeerAuth.ComputeNamedPipeName(_stateDirectory, _request.SessionId, _request.AgentEpoch)
            : HolderIpcPeerAuth.ComputeUnixSocketPath(_stateDirectory, _request.SessionId, _request.AgentEpoch);

        HolderIpcListener listener = new(_socketOrPipePath, _options.RequirePeerCredentialCheck);
        listener.Bind();
        _ipcListener = listener;

        RenewLeaseInternal(_parentLeaseTtl);
        await PersistMetadataAsync(exited: false, ct).ConfigureAwait(false);

        StartBackgroundLoops();
    }

    private void StartBackgroundLoops()
    {
        _stdoutTask = BackgroundTaskRunner.RunDetached(PumpStdoutAsync);
        _stderrTask = BackgroundTaskRunner.RunDetached(PumpStderrAsync);
        _exitTask = BackgroundTaskRunner.RunDetached(MonitorChildExitAsync);
        _acceptTask = BackgroundTaskRunner.RunDetached(AcceptClientsLoopAsync);

        TimeSpan quarterTtl = TimeSpan.FromTicks(_parentLeaseTtl.Ticks / 4);
        TimeSpan interval = quarterTtl < s_minTimerInterval
            ? s_minTimerInterval
            : (quarterTtl > s_maxTimerInterval ? s_maxTimerInterval : quarterTtl);

        _leaseTimer = BackgroundTaskRunner.CreateDetachedTimer(
            _timeProvider,
            static state => ((HolderServer)state!).CheckLeaseExpiration(),
            this,
            interval,
            interval);
    }

    private async Task PumpStdoutAsync()
    {
        if (_childHandle is null || _journal is null)
        {
            return;
        }

        try
        {
            await foreach (TimestampedLine line in _childHandle.ReadLinesAsync(0, _serverCts.Token).ConfigureAwait(false))
            {
                await _journal.AppendAsync(HolderFrameKind.Stdout, line.LineNumber, line.ReadAtUtc, line.Payload, _serverCts.Token)
                    .ConfigureAwait(false);
                await ForwardLiveFrameAsync(HolderFrameKind.Stdout, line.LineNumber, line.ReadAtUtc.UtcTicks, line.Payload)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_serverCts.IsCancellationRequested)
        {
            // Expected during server shutdown.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Child stream closed.
        }
    }

    private async Task PumpStderrAsync()
    {
        if (_childHandle is null || _journal is null)
        {
            return;
        }

        try
        {
            await foreach (string line in _childHandle.ReadStderrAsync(_serverCts.Token).ConfigureAwait(false))
            {
                ulong lineNumber = ++_stderrLineCounter;
                DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
                byte[] utf8 = Encoding.UTF8.GetBytes(line);
                await _journal.AppendAsync(HolderFrameKind.Stderr, lineNumber, nowUtc, utf8, _serverCts.Token)
                    .ConfigureAwait(false);
                await ForwardLiveFrameAsync(HolderFrameKind.Stderr, lineNumber, nowUtc.UtcTicks, utf8)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_serverCts.IsCancellationRequested)
        {
            // Expected during server shutdown.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Child stream closed.
        }
    }

    private async Task ForwardLiveFrameAsync(
        HolderFrameKind kind,
        ulong lineNumber,
        long timestampUtcTicks,
        ReadOnlyMemory<byte> payload)
    {
        await _dispatchGate.WaitAsync(_serverCts.Token).ConfigureAwait(false);
        try
        {
            ClientSession? client = Volatile.Read(ref _activeClient);
            if (client is null || !client.TryAdvanceSentLine(kind, lineNumber))
            {
                return;
            }

            HolderIpcMessage message = new()
            {
                Type = kind == HolderFrameKind.Stdout ? "stdout" : "stderr",
                LineNumber = lineNumber,
                TimestampUtcTicks = timestampUtcTicks,
                PayloadBase64 = Convert.ToBase64String(payload.Span),
            };
            await client.TrySendAsync(message, _serverCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private async Task MonitorChildExitAsync()
    {
        if (_childHandle is null || _journal is null)
        {
            return;
        }

        ProcessExitInfo exitInfo;
        try
        {
            exitInfo = await _childHandle.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            exitInfo = new ProcessExitInfo(null, ProcessExitReason.Crash, ex.Message)
            {
                ExitedAtUtc = _timeProvider.GetUtcNow(),
            };
        }

        await DrainStreamPumpsAsync().ConfigureAwait(false);

        if (Volatile.Read(ref _leaseExpired) != 0)
        {
            exitInfo = exitInfo with { Reason = ProcessExitReason.LeaseExpired };
        }

        await FinalizeExitAsync(exitInfo).ConfigureAwait(false);
    }

    private async Task DrainStreamPumpsAsync()
    {
        TimeSpan drain = TimeSpan.FromMilliseconds(DefaultStdoutDrainMs);
#pragma warning disable VSTHRD003
        if (_stdoutTask is not null)
        {
            await _stdoutTask.WaitAsync(drain).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (_stderrTask is not null)
        {
            await _stderrTask.WaitAsync(drain).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
#pragma warning restore VSTHRD003
    }

    private async Task FinalizeExitAsync(ProcessExitInfo exitInfo)
    {
        Interlocked.Exchange(ref _exited, 1);
        _leaseTimer?.Dispose();

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(exitInfo, HolderJsonContext.Default.ProcessExitInfo);
        DateTimeOffset exitedAt = exitInfo.ExitedAtUtc ?? _timeProvider.GetUtcNow();

        await _journal!.AppendAsync(HolderFrameKind.Exit, 0, exitedAt, payload, CancellationToken.None)
            .ConfigureAwait(false);
        LocalProcessHost.ZeroAndDeleteSecrets([], _secretsDirectory);
        await PersistMetadataSafelyAsync(exited: true).ConfigureAwait(false);
        await BroadcastExitAsync(exitInfo).ConfigureAwait(false);

        if (!OperatingSystem.IsWindows())
        {
            SecureFileOperations.TryDeleteFile(_socketOrPipePath);
        }

        DisposeListener();
        _ = _completionTcs.TrySetResult();
    }

    private async Task BroadcastExitAsync(ProcessExitInfo exitInfo)
    {
        await _dispatchGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ClientSession? client = Volatile.Read(ref _activeClient);
            if (client is not null)
            {
                HolderIpcMessage message = new() { Type = "exit", ExitInfo = exitInfo };
                await client.TrySendAsync(message, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private async Task AcceptClientsLoopAsync()
    {
        while (!_serverCts.IsCancellationRequested && Volatile.Read(ref _exited) == 0)
        {
            HolderIpcListener? listener = Volatile.Read(ref _ipcListener);
            if (listener is null)
            {
                break;
            }

            Stream? stream = await listener.AcceptClientAsync(_serverCts.Token).ConfigureAwait(false);
            if (stream is null)
            {
                break;
            }

#pragma warning disable VSTHRD103 // Timeout of 0ms is a non-blocking try-acquire.
            if (_serverCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_clientSlots.Wait(0, CancellationToken.None))
#pragma warning restore VSTHRD103
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            Task clientTask;
            try
            {
                clientTask = BackgroundTaskRunner.RunDetached(() => ServeClientWithSlotAsync(stream));
            }
            catch
            {
                _clientSlots.Release();
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            if (!clientTask.IsCompleted)
            {
                _activeClients.TryAdd(clientTask, 0);
                _ = clientTask.ContinueWith(
                    static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
                    _activeClients,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private async Task ServeClientWithSlotAsync(Stream stream)
    {
        try
        {
            await ServeClientAsync(stream).ConfigureAwait(false);
        }
        finally
        {
            _clientSlots.Release();
        }
    }

    private async Task ServeClientAsync(Stream stream)
    {
        using ClientSession session = new(stream, _serverCts.Token);
        System.IO.Pipelines.PipeReader reader = System.IO.Pipelines.PipeReader.Create(
            stream,
            new System.IO.Pipelines.StreamPipeReaderOptions(bufferSize: 4096, leaveOpen: true));
        try
        {
            while (!session.CancellationToken.IsCancellationRequested)
            {
                HolderIpcCommand? command = await HolderIpcTransport
                    .ReadJsonLineAsync(reader, HolderJsonContext.Default.HolderIpcCommand, session.CancellationToken)
                    .ConfigureAwait(false);
                if (command is null)
                {
                    break;
                }

                bool keepOpen = await HandleCommandAsync(session, command).ConfigureAwait(false);
                if (!keepOpen)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or JsonException)
        {
            // Client disconnected or was superseded.
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
            ClearActiveClientIfSame(session);
        }
    }

    private async Task<bool> HandleCommandAsync(ClientSession session, HolderIpcCommand command)
    {
        switch (command.Type)
        {
            case "attach":
                await HandleAttachAsync(session, command).ConfigureAwait(false);
                return true;

            case "stdin":
                await HandleStdinAsync(command).ConfigureAwait(false);
                return true;

            case "signal":
                await HandleSignalAsync(command).ConfigureAwait(false);
                return true;

            case "renew_lease":
                await HandleRenewLeaseAsync(session, command).ConfigureAwait(false);
                return true;

            case "detach":
                ClearActiveClientIfSame(session);
                return false;

            default:
                await session.TrySendAsync(
                    new HolderIpcMessage { Type = "error", Message = $"Unknown command '{command.Type}'." },
                    session.CancellationToken).ConfigureAwait(false);
                return true;
        }
    }

    private async Task HandleAttachAsync(ClientSession session, HolderIpcCommand command)
    {
        ulong afterStdout = command.AfterStdoutLine ?? 0;
        ulong afterStderr = command.AfterStderrLine ?? 0;
        if (command.LeaseTtlMs is { } leaseMs && leaseMs > 0)
        {
            RenewLeaseInternal(TimeSpan.FromMilliseconds(leaseMs));
            await PersistMetadataSafelyAsync(exited: Volatile.Read(ref _exited) != 0).ConfigureAwait(false);
        }

        await _dispatchGate.WaitAsync(session.CancellationToken).ConfigureAwait(false);
        try
        {
            ReplaceActiveClient(session, afterStdout, afterStderr);
            await SendAttachedAndReplayLockedAsync(session, afterStdout, afterStderr).ConfigureAwait(false);
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private async Task SendAttachedAndReplayLockedAsync(ClientSession session, ulong afterStdout, ulong afterStderr)
    {
        HolderIpcMessage attached = new()
        {
            Type = "attached",
            Identity = _childIdentity,
            LeaseExpiresAtUtc = LeaseExpiresAtUtc,
            LastStdoutLine = _journal!.LastStdoutLine,
            LastStderrLine = _journal.LastStderrLine,
        };
        await session.TrySendAsync(attached, session.CancellationToken).ConfigureAwait(false);

        await ReplayFramesAsync(session, HolderFrameKind.Stdout, afterStdout).ConfigureAwait(false);
        await ReplayFramesAsync(session, HolderFrameKind.Stderr, afterStderr).ConfigureAwait(false);

        ProcessExitInfo? exitInfo = _journal.ExitInfo;
        if (exitInfo is not null)
        {
            await session.TrySendAsync(new HolderIpcMessage { Type = "exit", ExitInfo = exitInfo }, session.CancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task ReplayFramesAsync(ClientSession session, HolderFrameKind kind, ulong afterLine)
    {
        IReadOnlyList<HolderFrame> frames = _journal!.ReadFramesAfter(kind, afterLine);
        string messageType = kind == HolderFrameKind.Stdout ? "stdout" : "stderr";
        for (int i = 0; i < frames.Count; i++)
        {
            HolderFrame frame = frames[i];
            if (!session.TryAdvanceSentLine(kind, frame.LineNumber))
            {
                continue;
            }

            HolderIpcMessage msg = new()
            {
                Type = messageType,
                LineNumber = frame.LineNumber,
                TimestampUtcTicks = frame.TimestampUtc.UtcTicks,
                PayloadBase64 = Convert.ToBase64String(frame.Payload.Span),
            };
            await session.TrySendAsync(msg, session.CancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleStdinAsync(HolderIpcCommand command)
    {
        if (_childHandle is null || Volatile.Read(ref _exited) != 0)
        {
            return;
        }

        byte[] payload = string.IsNullOrEmpty(command.PayloadBase64)
            ? []
            : Convert.FromBase64String(command.PayloadBase64);
        await _childHandle.WriteLineAsync(payload, _serverCts.Token).ConfigureAwait(false);
    }

    private async Task HandleSignalAsync(HolderIpcCommand command)
    {
        if (_childHandle is null || command.Signal is null || Volatile.Read(ref _exited) != 0)
        {
            return;
        }

        await _childHandle.SignalAsync(command.Signal.Value, _serverCts.Token).ConfigureAwait(false);
    }

    private async Task HandleRenewLeaseAsync(ClientSession session, HolderIpcCommand command)
    {
        TimeSpan extension = command.ExtensionMs is { } ms && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : _parentLeaseTtl;
        DateTimeOffset expiresAt = RenewLeaseInternal(extension);
        await PersistMetadataSafelyAsync(exited: Volatile.Read(ref _exited) != 0).ConfigureAwait(false);
        await session.TrySendAsync(
            new HolderIpcMessage { Type = "lease_renewed", LeaseExpiresAtUtc = expiresAt },
            session.CancellationToken).ConfigureAwait(false);
    }

    private DateTimeOffset RenewLeaseInternal(TimeSpan extension)
    {
        DateTimeOffset candidate = _timeProvider.GetUtcNow() + extension;
        lock (_leaseGate)
        {
            if (candidate > _leaseExpiresAtUtc)
            {
                _leaseExpiresAtUtc = candidate;
            }

            return _leaseExpiresAtUtc;
        }
    }

    private void CheckLeaseExpiration()
    {
        if (Volatile.Read(ref _exited) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        if (nowUtc < LeaseExpiresAtUtc)
        {
            return;
        }

        if (Interlocked.Exchange(ref _leaseExpired, 1) != 0)
        {
            return;
        }

        _ = TerminateForLeaseExpiryAsync();
    }

    private async Task TerminateForLeaseExpiryAsync()
    {
        try
        {
            if (_logger is not null)
            {
                LogLeaseExpired(_logger, _request.SessionId.Value, _request.AgentEpoch);
            }

            await TerminateChildIfRunningAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
            {
                LogLeaseExpiryTerminationFailed(_logger, ex, _request.SessionId.Value, _request.AgentEpoch);
            }
        }
    }

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Warning,
        Message = "Parent lease expired for session {SessionId} epoch {AgentEpoch}; terminating child process.")]
    private static partial void LogLeaseExpired(ILogger logger, string sessionId, ulong agentEpoch);

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Warning,
        Message = "Failed to terminate child process after lease expiration for session {SessionId} epoch {AgentEpoch}.")]
    private static partial void LogLeaseExpiryTerminationFailed(ILogger logger, Exception ex, string sessionId, ulong agentEpoch);

    private async Task TerminateChildIfRunningAsync()
    {
        if (_childHandle is null || Volatile.Read(ref _exited) != 0)
        {
            return;
        }

        try
        {
            await _childHandle.SignalAsync(ProcessSignal.Terminate, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Process already exited.
        }
    }

    private async Task<bool> AwaitBackgroundTasksAsync()
    {
#pragma warning disable VSTHRD003
        Task?[] tasks = [_stdoutTask, _stderrTask, _exitTask, _acceptTask];
        for (int i = 0; i < tasks.Length; i++)
        {
            Task? task = tasks[i];
            if (task is not null)
            {
                await task.WaitAsync(s_drainWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        Task[] activeSnapshot = [.. _activeClients.Keys];
        if (activeSnapshot.Length == 0)
        {
            return true;
        }

        try
        {
            await Task.WhenAll(activeSnapshot).WaitAsync(s_drainWait).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            return true;
        }
#pragma warning restore VSTHRD003
    }

    private async Task PersistMetadataAsync(bool exited, CancellationToken ct)
    {
        HolderMetadata metadata = new()
        {
            SessionId = _request.SessionId,
            AgentEpoch = _request.AgentEpoch,
            ChildIdentity = _childIdentity,
            HolderProcessId = Environment.ProcessId,
            HolderStartTimeUtcTicks = _holderStartTimeUtcTicks,
            SocketOrPipePath = _socketOrPipePath!,
            JournalPath = _journalPath!,
            SecretsDirectory = _secretsDirectory,
            LeaseExpiresAtUtc = LeaseExpiresAtUtc,
            StateDirectory = _stateDirectory,
            Exited = exited,
        };
        await SecureFileOperations.WriteAtomicRestrictedJsonAsync(
            _metadataPath!,
            metadata,
            HolderJsonContext.Default.HolderMetadata,
            ct).ConfigureAwait(false);
    }

    private async Task PersistMetadataSafelyAsync(bool exited)
    {
        try
        {
            await PersistMetadataAsync(exited, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort metadata refresh.
        }
    }

    private void ReplaceActiveClient(ClientSession next, ulong afterStdout, ulong afterStderr)
    {
        next.InitializeSentLines(afterStdout, afterStderr);
        ClientSession? previous;
        lock (_clientGate)
        {
            previous = _activeClient;
            _activeClient = next;
        }

        if (previous is not null && !ReferenceEquals(previous, next))
        {
            previous.Cancel();
        }
    }

    private void ClearActiveClientIfSame(ClientSession session)
    {
        lock (_clientGate)
        {
            if (ReferenceEquals(_activeClient, session))
            {
                _activeClient = null;
            }
        }
    }

    private void DisconnectActiveClient()
    {
        ClientSession? client;
        lock (_clientGate)
        {
            client = _activeClient;
            _activeClient = null;
        }

        client?.Cancel();
    }

    private void DisposeListener()
    {
        HolderIpcListener? listener = Interlocked.Exchange(ref _ipcListener, null);
        listener?.Dispose();
    }

    private static string ResolveSecretsDirectory(AgentLaunchPlan plan)
    {
        string baseTempDir = plan.Environment.TryGetValue("TMPDIR", out string? envTemp)
            && !string.IsNullOrWhiteSpace(envTemp)
            ? envTemp
            : Path.GetTempPath();
        return Path.Combine(baseTempDir, ".secrets");
    }

    private sealed class ClientSession : IDisposable
    {
        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _cts;
        private ulong _lastSentStdoutLine;
        private ulong _lastSentStderrLine;

        public ClientSession(Stream stream, CancellationToken serverToken)
        {
            _stream = stream;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        }

        public CancellationToken CancellationToken => _cts.Token;

        public void InitializeSentLines(ulong afterStdout, ulong afterStderr)
        {
            Volatile.Write(ref _lastSentStdoutLine, afterStdout);
            Volatile.Write(ref _lastSentStderrLine, afterStderr);
        }

        public bool TryAdvanceSentLine(HolderFrameKind kind, ulong lineNumber)
        {
            if (kind == HolderFrameKind.Stdout)
            {
                if (lineNumber <= Volatile.Read(ref _lastSentStdoutLine))
                {
                    return false;
                }

                Volatile.Write(ref _lastSentStdoutLine, lineNumber);
                return true;
            }

            if (lineNumber <= Volatile.Read(ref _lastSentStderrLine))
            {
                return false;
            }

            Volatile.Write(ref _lastSentStderrLine, lineNumber);
            return true;
        }

        public async Task TrySendAsync(HolderIpcMessage message, CancellationToken ct)
        {
            try
            {
                await HolderIpcTransport.WriteJsonLineAsync(
                    _stream,
                    message,
                    HolderJsonContext.Default.HolderIpcMessage,
                    _writeLock,
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                Cancel();
            }
        }

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        public void Dispose()
        {
            _cts.Dispose();
            _stream.Dispose();
            _writeLock.Dispose();
        }
    }
}
