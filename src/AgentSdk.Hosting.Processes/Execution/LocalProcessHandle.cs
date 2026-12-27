using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Security;
using AgentSdk.Hosting.Processes.Execution.Native;
using AgentSdk.Hosting.Processes.Framing;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Supervises a local OS child process with bounded stdout/stderr channels, concurrent draining,
/// resource monitoring, graceful-to-hard termination ladders, secret cleanup, and accurate exit classification.
/// </summary>
public sealed class LocalProcessHandle : IProcessHandle
{
    private const int DefaultMaxStderrTailLines = 64;
    private const int DefaultMaxStderrTailChars = 16 * 1024;
    private const int CoalesceWriteThresholdBytes = 64 * 1024;

    private static readonly byte[] s_newline = [(byte)'\n'];
    private static readonly TimeSpan s_drainGrace = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_resourceSampleInterval = TimeSpan.FromSeconds(1);

    private readonly Process _process;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyList<string> _secretFiles;
    private readonly string? _secretsDirectory;
    private readonly ProcessContainmentPolicy _policy;
    private readonly Win32JobObject? _jobObject;
    private readonly IHostAdmissionController? _admissionController;
    private readonly DateTimeOffset _startedAtUtc;
    private readonly string? _linuxCgroupPath;
    private readonly Channel<TimestampedLine> _stdoutChannel;
    private readonly Channel<string> _stderrChannel;
    private readonly StderrTailBuffer _stderrTail;
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly PooledBufferWriter _stdinWriteBuffer = new(1024);
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly CancellationTokenSource _exitCts = new();
    private readonly ITimer? _resourceMonitorTimer;
    private readonly Task _stdoutPumpTask;
    private readonly Task _stderrPumpTask;
    private readonly Task<ProcessExitInfo> _exitTask;

    private long _lastIoActivityTicks = -1;
    private long _peakMemoryBytes;
    private long _lastCpuTimeTicks;
    private int _samplingResources;
    private int _explicitTerminate;
    private int _killedForMemory;
    private int _secretsCleaned;
    private int _slotReleased;
    private int _disposed;

    internal LocalProcessHandle(
        Process process,
        TimeProvider timeProvider,
        IReadOnlyList<string> secretFiles,
        string? secretsDirectory,
        ProcessContainmentPolicy policy,
        Win32JobObject? jobObject,
        IHostAdmissionController? admissionController,
        DateTimeOffset startedAtUtc)
    {
        _process = process;
        _timeProvider = timeProvider;
        _secretFiles = secretFiles;
        _secretsDirectory = secretsDirectory;
        _policy = policy;
        _jobObject = jobObject;
        _admissionController = admissionController;
        _startedAtUtc = startedAtUtc;
        ProcessId = process.Id;

        if (OperatingSystem.IsLinux())
        {
            _linuxCgroupPath = LinuxContainment.TryGetCgroupV2Path(ProcessId);
        }

        _stdoutChannel = Channel.CreateBounded<TimestampedLine>(new BoundedChannelOptions(Math.Max(1, policy.StdoutChannelCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _stderrChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(1, policy.StderrChannelCapacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _stderrTail = new StderrTailBuffer(DefaultMaxStderrTailLines, DefaultMaxStderrTailChars);

        _stdoutPumpTask = BackgroundTaskRunner.RunDetached(PumpStdoutAsync);
        _stderrPumpTask = BackgroundTaskRunner.RunDetached(PumpStderrAsync);
        _exitTask = BackgroundTaskRunner.RunDetached(MonitorExitAsync);
        _resourceMonitorTimer = StartResourceMonitorIfNeeded();
    }

    /// <inheritdoc />
    public int ProcessId { get; }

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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _stdinLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Stream stdin = _process.StandardInput.BaseStream;
            if (line.IsEmpty)
            {
                await stdin.WriteAsync(s_newline, ct).ConfigureAwait(false);
            }
            else if (line.Length <= CoalesceWriteThresholdBytes)
            {
                _stdinWriteBuffer.Clear();
                int totalLen = line.Length + 1;
                Span<byte> dest = _stdinWriteBuffer.GetSpan(totalLen);
                line.Span.CopyTo(dest);
                dest[line.Length] = (byte)'\n';
                _stdinWriteBuffer.Advance(totalLen);
                await stdin.WriteAsync(_stdinWriteBuffer.WrittenMemory, ct).ConfigureAwait(false);
            }
            else
            {
                await stdin.WriteAsync(line, ct).ConfigureAwait(false);
                await stdin.WriteAsync(s_newline, ct).ConfigureAwait(false);
            }

            await stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TimestampedLine> ReadLinesAsync(
        ulong afterLine = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (TimestampedLine line in _stdoutChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (line.LineNumber > afterLine)
            {
                yield return line;
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> ReadStderrAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (string line in _stderrChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    /// <inheritdoc />
    public async Task SignalAsync(ProcessSignal signal, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        switch (signal)
        {
            case ProcessSignal.Interrupt:
                // Interrupt (SIGINT) must NOT mark _explicitTerminate so clean exit 0 remains ProcessExitReason.Normal.
                TrySendInterrupt();
                return;

            case ProcessSignal.Terminate:
                Interlocked.Exchange(ref _explicitTerminate, 1);
                TrySendGracefulTerminate();
                await EscalateAfterGracePeriodAsync(ct).ConfigureAwait(false);
                return;

            case ProcessSignal.Kill:
                Interlocked.Exchange(ref _explicitTerminate, 1);
                KillTreeHard();
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(signal), signal, "Unsupported process signal.");
        }
    }

    /// <inheritdoc />
    public Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default)
    {
        return _exitTask.WaitAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!_exitTask.IsCompleted)
            {
                Interlocked.Exchange(ref _explicitTerminate, 1);
                TrySendGracefulTerminate();
                await EscalateAfterGracePeriodAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await _pumpCts.CancelAsync().ConfigureAwait(false);
            // These background tasks are started on the ThreadPool in the constructor and never capture a SynchronizationContext.
#pragma warning disable VSTHRD003
            await _stdoutPumpTask.WaitAsync(s_drainGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _stderrPumpTask.WaitAsync(s_drainGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)_exitTask.WaitAsync(s_drainGrace)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            await _exitCts.CancelAsync().ConfigureAwait(false);
            await ((Task)_exitTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore VSTHRD003
        }
        finally
        {
            _resourceMonitorTimer?.Dispose();
            DisposeStreamQuietly(_process.StandardInput);
            DisposeStreamQuietly(_process.StandardOutput);
            DisposeStreamQuietly(_process.StandardError);

            _jobObject?.Dispose();
            _process.Dispose();
            _stdinWriteBuffer.Dispose();
            _stdinLock.Dispose();
            _pumpCts.Dispose();
            _exitCts.Dispose();
            CleanupSecrets();
            ReleaseAdmissionSlot();
        }
    }

    private ITimer? StartResourceMonitorIfNeeded()
    {
        ProcessResourceLimits limits = _policy.Limits;
        bool monitorMac = OperatingSystem.IsMacOS() && (limits.MemoryMaxBytes is > 0 || limits.CpuQuotaPercent is > 0);
        bool monitorLinux = OperatingSystem.IsLinux()
            && limits.MemoryMaxBytes is > 0
            && LinuxContainment.IsDedicatedScope(_linuxCgroupPath);

        if (!monitorMac && !monitorLinux)
        {
            return null;
        }

        return BackgroundTaskRunner.CreateDetachedTimer(
            _timeProvider,
            static state => ((LocalProcessHandle)state!).SampleResources(),
            this,
            s_resourceSampleInterval,
            s_resourceSampleInterval);
    }

    private void SampleResources()
    {
        if (Volatile.Read(ref _disposed) != 0 || _exitTask.IsCompleted)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _samplingResources, 1, 0) != 0)
        {
            return;
        }

        try
        {
            long? currentMemoryBytes = SamplePlatformMemoryBytes();
            if (currentMemoryBytes is { } memoryBytes && memoryBytes > 0)
            {
                RecordMemorySampleAndEnforceLimit(memoryBytes);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _samplingResources, 0);
        }
    }

    private long? SamplePlatformMemoryBytes()
    {
        if (OperatingSystem.IsMacOS())
        {
            (long footprint, TimeSpan cpuTime, int count) = MacOsContainment.SampleProcessTree(ProcessId);
            if (count > 0)
            {
                UpdateMax(ref _lastCpuTimeTicks, cpuTime.Ticks);
                return footprint;
            }

            return null;
        }

        if (OperatingSystem.IsLinux() && LinuxContainment.IsDedicatedScope(_linuxCgroupPath))
        {
            if (LinuxContainment.HasOomKillEvent(_linuxCgroupPath))
            {
                Interlocked.Exchange(ref _killedForMemory, 1);
                return null;
            }

            return LinuxContainment.TryReadMemoryCurrentBytes(_linuxCgroupPath);
        }

        return null;
    }

    private void RecordMemorySampleAndEnforceLimit(long memoryBytes)
    {
        UpdateMax(ref _peakMemoryBytes, memoryBytes);
        AgentSdkDiagnostics.ProcessMemoryUsage.Record(
            memoryBytes,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProcessHostKindTag, "local"));

        if (_policy.Limits.MemoryMaxBytes is { } maxBytes && maxBytes > 0 && memoryBytes > maxBytes)
        {
            Interlocked.Exchange(ref _killedForMemory, 1);
            AgentSdkDiagnostics.ProcessWatchdogKills.Add(
                1,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.WatchdogReasonTag, "memory_limit"));
            KillTreeHard();
        }
    }

    private async Task PumpStdoutAsync()
    {
        Exception? fault = null;
        try
        {
            int maxLineBytes = Math.Max(1, _policy.Limits.MaxStdoutLineBytes);
            Utf8LinePipeReader reader = new(_process.StandardOutput.BaseStream, _timeProvider, maxLineBytes);
            await foreach (TimestampedLine line in reader.ReadLinesAsync(_pumpCts.Token).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _lastIoActivityTicks, _timeProvider.GetUtcNow().UtcTicks);
                await _stdoutChannel.Writer.WriteAsync(line, _pumpCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_pumpCts.IsCancellationRequested)
        {
            // Expected on dispose.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            fault = ex;
        }
        finally
        {
            _stdoutChannel.Writer.TryComplete(fault);
        }
    }

    private async Task PumpStderrAsync()
    {
        try
        {
            int maxLineBytes = Math.Max(1, _policy.Limits.MaxStderrLineChars);
            Utf8LinePipeReader reader = new(_process.StandardError.BaseStream, _timeProvider, maxLineBytes);
            await foreach (string text in reader.ReadLinesAsStringsAsync(_pumpCts.Token).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _lastIoActivityTicks, _timeProvider.GetUtcNow().UtcTicks);
                _stderrTail.Append(text);
                _ = _stderrChannel.Writer.TryWrite(text);
            }
        }
        catch (AgentProtocolException)
        {
            _stderrTail.Append("[stderr line exceeded maximum length]");
        }
        catch (OperationCanceledException) when (_pumpCts.IsCancellationRequested)
        {
            // Expected on dispose.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Stream closed during teardown.
        }
        finally
        {
            _stderrChannel.Writer.TryComplete();
        }
    }

    private async Task<ProcessExitInfo> MonitorExitAsync()
    {
        (int? exitCode, string? signalName, bool wasSignaled) = await WaitForExitStatusCoreAsync()
            .ConfigureAwait(false);

        // Drain stdout and stderr briefly so trailing frames and stderr tail lines are observed before exit completes.
        await _stdoutPumpTask.WaitAsync(s_drainGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _stderrPumpTask.WaitAsync(s_drainGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        _resourceMonitorTimer?.Dispose();
        return FinalizeExitInfo(exitCode, signalName, wasSignaled);
    }

    private async Task<(int? ExitCode, string? SignalName, bool WasSignaled)> WaitForExitStatusCoreAsync()
    {
        try
        {
#if NET11_0_OR_GREATER
            ProcessExitStatus status = await _process.WaitForExitStatusAsync(_exitCts.Token).ConfigureAwait(false);
            string? signalName = ProcessExitClassifier.ResolveSignalName(status.Signal, status.ExitCode);
            bool wasSignaled = status.Signal is not null || Volatile.Read(ref _explicitTerminate) != 0;
            return (status.ExitCode, signalName, wasSignaled);
#else
            await _process.WaitForExitAsync(_exitCts.Token).ConfigureAwait(false);
            int exitCode = _process.ExitCode;
            string? signalName = ProcessExitClassifier.ResolveSignalNameFromExitCode(exitCode);
            bool wasSignaled = signalName is not null || Volatile.Read(ref _explicitTerminate) != 0;
            return (exitCode, signalName, wasSignaled);
#endif
        }
        catch (OperationCanceledException) when (_exitCts.IsCancellationRequested)
        {
            return (null, null, true);
        }
        catch (InvalidOperationException)
        {
            return (null, null, Volatile.Read(ref _explicitTerminate) != 0);
        }
    }

    private ProcessExitInfo FinalizeExitInfo(int? exitCode, string? signalName, bool wasSignaled)
    {
        DateTimeOffset exitedAtUtc = _timeProvider.GetUtcNow();
        TimeSpan? totalCpu = TryGetTotalProcessorTime();
        long? peakMemory = TryGetPeakMemoryBytes();
        bool explicitTerminate = Volatile.Read(ref _explicitTerminate) != 0;
        bool killedForMemory = Volatile.Read(ref _killedForMemory) != 0;
        bool cgroupOom = OperatingSystem.IsLinux()
            && LinuxContainment.IsDedicatedScope(_linuxCgroupPath)
            && LinuxContainment.HasOomKillEvent(_linuxCgroupPath);

        CleanupSecrets();
        ReleaseAdmissionSlot();

        ProcessExitReason reason = ProcessExitClassifier.ClassifyExitReason(
            exitCode, signalName, wasSignaled, explicitTerminate, killedForMemory, cgroupOom);
        RecordExitTelemetry(reason, totalCpu, peakMemory);

        return new ProcessExitInfo(exitCode, reason, SecretRedactor.Redact(_stderrTail.GetText()))
        {
            Signal = signalName,
            ExitedAtUtc = exitedAtUtc >= _startedAtUtc ? exitedAtUtc : _startedAtUtc,
            TotalProcessorTime = totalCpu,
            PeakMemoryBytes = peakMemory,
        };
    }

    private void TrySendInterrupt() => PlatformProcessSignaler.SendInterrupt(_process, ProcessId);

    private void TrySendGracefulTerminate() => PlatformProcessSignaler.SendGracefulTerminate(_process, ProcessId, _jobObject);

    private async Task EscalateAfterGracePeriodAsync(CancellationToken ct)
    {
        if (_exitTask.IsCompleted)
        {
            return;
        }

        TimeSpan grace = _policy.GracefulShutdownTimeout;
        if (grace > TimeSpan.Zero)
        {
            using CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task delayTask = Task.Delay(grace, _timeProvider, delayCts.Token);
#pragma warning disable VSTHRD003
            Task finished = await Task.WhenAny(_exitTask, delayTask).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            await delayCts.CancelAsync().ConfigureAwait(false);
            if (finished == _exitTask)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();
        }

        if (!_exitTask.IsCompleted)
        {
            KillTreeHard();
        }
    }

    private void KillTreeHard() =>
        PlatformProcessSignaler.KillTreeHard(_process, ProcessId, _jobObject, _linuxCgroupPath);

    private TimeSpan? TryGetTotalProcessorTime()
    {
        long sampledTicks = Volatile.Read(ref _lastCpuTimeTicks);
        if (sampledTicks > 0)
        {
            return TimeSpan.FromTicks(sampledTicks);
        }

        try
        {
            return _process.TotalProcessorTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or ObjectDisposedException)
        {
            return null;
        }
    }

    private long? TryGetPeakMemoryBytes()
    {
        long sampledBytes = Volatile.Read(ref _peakMemoryBytes);
        if (sampledBytes > 0)
        {
            return sampledBytes;
        }

        try
        {
            long workingSet = _process.PeakWorkingSet64;
            return workingSet > 0 ? workingSet : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or ObjectDisposedException)
        {
            return null;
        }
    }

    private static void RecordExitTelemetry(ProcessExitReason reason, TimeSpan? totalCpu, long? peakMemory)
    {
        AgentSdkDiagnostics.ProcessExits.Add(
            1,
            new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProcessExitReasonTag, reason.ToString()));

        if (totalCpu is { } cpu && cpu > TimeSpan.Zero)
        {
            AgentSdkDiagnostics.ProcessCpuTime.Add(
                cpu.TotalSeconds,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProcessHostKindTag, "local"));
        }

        if (peakMemory is { } mem && mem > 0)
        {
            AgentSdkDiagnostics.ProcessMemoryUsage.Record(
                mem,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProcessHostKindTag, "local"));
        }
    }

    private void CleanupSecrets()
    {
        if (Interlocked.Exchange(ref _secretsCleaned, 1) != 0)
        {
            return;
        }

        LocalProcessHost.ZeroAndDeleteSecrets(_secretFiles, _secretsDirectory);
    }

    private void ReleaseAdmissionSlot()
    {
        if (Interlocked.Exchange(ref _slotReleased, 1) != 0)
        {
            return;
        }

        _admissionController?.ReleaseProcessSlot();
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        long current;
        do
        {
            current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, candidate, current) != current);
    }

    private static void DisposeStreamQuietly(IDisposable? disposable)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Stream was already torn down or never opened.
        }
    }

    private sealed class StderrTailBuffer
    {
        private readonly Lock _gate = new();
        private readonly Queue<string> _lines = new();
        private readonly int _maxLines;
        private readonly int _maxChars;
        private int _totalChars;

        public StderrTailBuffer(int maxLines, int maxChars)
        {
            _maxLines = maxLines;
            _maxChars = maxChars;
        }

        public void Append(string line)
        {
            lock (_gate)
            {
                _lines.Enqueue(line);
                _totalChars += line.Length + 1;

                while (_lines.Count > _maxLines || _totalChars > _maxChars)
                {
                    if (_lines.Count == 0)
                    {
                        break;
                    }

                    string evicted = _lines.Dequeue();
                    _totalChars -= evicted.Length + 1;
                }
            }
        }

        public string GetText()
        {
            lock (_gate)
            {
                if (_lines.Count == 0)
                {
                    return string.Empty;
                }

                StringBuilder builder = new(_totalChars);
                bool first = true;
                foreach (string line in _lines)
                {
                    if (!first)
                    {
                        builder.Append('\n');
                    }

                    builder.Append(line);
                    first = false;
                }

                return builder.ToString();
            }
        }
    }
}
