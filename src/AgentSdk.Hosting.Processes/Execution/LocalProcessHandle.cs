using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private const int WindowsStatusNoMemory = unchecked((int)0xC0000017);
    private const int WindowsStatusCommitmentLimit = unchecked((int)0xC000012D);
    private const int WindowsErrorNotEnoughMemory = 8;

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

        _stdoutPumpTask = Task.Run(PumpStdoutAsync);
        _stderrPumpTask = Task.Run(PumpStderrAsync);
        _exitTask = Task.Run(MonitorExitAsync);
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
            if (!line.IsEmpty)
            {
                await stdin.WriteAsync(line, ct).ConfigureAwait(false);
            }

            await stdin.WriteAsync(s_newline, ct).ConfigureAwait(false);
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
            DisposeStreamQuietly(() => _process.StandardInput.Dispose());
            DisposeStreamQuietly(() => _process.StandardOutput.Dispose());
            DisposeStreamQuietly(() => _process.StandardError.Dispose());

            _jobObject?.Dispose();
            _process.Dispose();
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

        return _timeProvider.CreateTimer(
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
            if (currentMemoryBytes is long memoryBytes && memoryBytes > 0)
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

        if (_policy.Limits.MemoryMaxBytes is long maxBytes && maxBytes > 0 && memoryBytes > maxBytes)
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
            await foreach (TimestampedLine line in reader.ReadLinesAsync(_pumpCts.Token).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _lastIoActivityTicks, _timeProvider.GetUtcNow().UtcTicks);
                string text = Encoding.UTF8.GetString(line.Payload.Span);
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
            string? signalName = ResolveSignalName(status.Signal, status.ExitCode);
            bool wasSignaled = status.Signal is not null || Volatile.Read(ref _explicitTerminate) != 0;
            return (status.ExitCode, signalName, wasSignaled);
#else
            await _process.WaitForExitAsync(_exitCts.Token).ConfigureAwait(false);
            int exitCode = _process.ExitCode;
            string? signalName = ResolveSignalNameFromExitCode(exitCode);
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

        ProcessExitReason reason = ClassifyExitReason(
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

    private static ProcessExitReason ClassifyExitReason(
        int? exitCode,
        string? signalName,
        bool wasSignaled,
        bool explicitTerminate,
        bool killedForMemory,
        bool cgroupOom)
    {
        if (killedForMemory)
        {
            return ProcessExitReason.MemoryLimitExceeded;
        }

        if (cgroupOom || IsWindowsMemoryExitCode(exitCode) || (exitCode == 137 && !explicitTerminate))
        {
            return ProcessExitReason.Oom;
        }

        if (exitCode == 0 && !explicitTerminate && !wasSignaled)
        {
            return ProcessExitReason.Normal;
        }

        if (IsCrashSignal(signalName))
        {
            return ProcessExitReason.Crash;
        }

        if (wasSignaled || explicitTerminate)
        {
            return ProcessExitReason.Signaled;
        }

        return ProcessExitReason.NonZeroExit;
    }

    private static bool IsWindowsMemoryExitCode(int? exitCode)
    {
        if (!OperatingSystem.IsWindows() || exitCode is null)
        {
            return false;
        }

        return exitCode.Value is WindowsStatusNoMemory or WindowsStatusCommitmentLimit or WindowsErrorNotEnoughMemory;
    }

    private static bool IsCrashSignal(string? signalName)
    {
        return signalName is "SIGSEGV" or "SIGABRT" or "SIGBUS" or "SIGILL" or "SIGFPE" or "SIGSYS";
    }

#if NET11_0_OR_GREATER
    private static string? ResolveSignalName(PosixSignal? signal, int? exitCode)
    {
        if (OperatingSystem.IsWindows() || signal is null)
        {
            return ResolveSignalNameFromExitCode(exitCode);
        }

        return signal.Value switch
        {
            PosixSignal.SIGHUP => "SIGHUP",
            PosixSignal.SIGINT => "SIGINT",
            PosixSignal.SIGQUIT => "SIGQUIT",
            PosixSignal.SIGTERM => "SIGTERM",
            PosixSignal.SIGKILL => "SIGKILL",
            _ => MapNumericSignal((int)signal.Value) ?? ResolveSignalNameFromExitCode(exitCode),
        };
    }
#endif

    private static string? ResolveSignalNameFromExitCode(int? exitCode)
    {
        if (OperatingSystem.IsWindows() || exitCode is null || exitCode.Value <= 128)
        {
            return null;
        }

        return MapNumericSignal(exitCode.Value - 128);
    }

    private static string? MapNumericSignal(int signalNumber) => signalNumber switch
    {
        4 => "SIGILL",
        6 => "SIGABRT",
        7 when OperatingSystem.IsLinux() => "SIGBUS",
        8 => "SIGFPE",
        9 => "SIGKILL",
        10 when OperatingSystem.IsMacOS() => "SIGBUS",
        11 => "SIGSEGV",
        12 when OperatingSystem.IsMacOS() => "SIGSYS",
        15 => "SIGTERM",
        31 when OperatingSystem.IsLinux() => "SIGSYS",
        > 0 => string.Concat("SIG", signalNumber.ToString(CultureInfo.InvariantCulture)),
        _ => null,
    };

    private void TrySendInterrupt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

#if NET11_0_OR_GREATER
        try
        {
            _ = _process.SafeHandle.Signal(PosixSignal.SIGINT);
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
#else
        if (OperatingSystem.IsLinux())
        {
            _ = LinuxContainment.TryKillProcess(ProcessId, LinuxContainment.SigInt);
        }
        else if (OperatingSystem.IsMacOS())
        {
            _ = MacOsContainment.TryKillProcess(ProcessId, MacOsContainment.SigInt);
        }
#endif
    }

    private void TrySendGracefulTerminate()
    {
        if (OperatingSystem.IsWindows())
        {
            if (_jobObject is not null && _jobObject.TryTerminate(1))
            {
                return;
            }

            TryKillProcessTree();
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            LinuxContainment.KillProcessTreeSweep(ProcessId, LinuxContainment.SigTerm);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacOsContainment.KillProcessTreeSweep(ProcessId, MacOsContainment.SigTerm);
            return;
        }

        TryKillProcessTree();
    }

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

    private void KillTreeHard()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = _jobObject?.TryTerminate(1);
            TryKillProcessTree();
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            _ = LinuxContainment.TryKillCgroup(_linuxCgroupPath);
            _ = LinuxContainment.TryKillProcessGroup(ProcessId, LinuxContainment.SigKill);
            TryKillProcessTree();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacOsContainment.KillProcessTreeSweep(ProcessId, MacOsContainment.SigKill);
            TryKillProcessTree();
            return;
        }

        TryKillProcessTree();
    }

    private void TryKillProcessTree()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Win32Exception)
        {
            // Best-effort termination during teardown.
        }
    }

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

        if (totalCpu is TimeSpan cpu && cpu > TimeSpan.Zero)
        {
            AgentSdkDiagnostics.ProcessCpuTime.Add(
                cpu.TotalSeconds,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProcessHostKindTag, "local"));
        }

        if (peakMemory is long mem && mem > 0)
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

    private static void DisposeStreamQuietly(Action disposeAction)
    {
        try
        {
            disposeAction();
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
