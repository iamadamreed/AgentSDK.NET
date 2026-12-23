using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Framing;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Supervises a local OS child process with concurrent stdout/stderr draining,
/// bounded stderr tail capture, signal delivery, and secret file zeroing/cleanup.
/// </summary>
/// <remarks>
/// Dedicated stdout and stderr pump tasks start immediately in the constructor to prevent OS pipe-buffer deadlocks.
/// On .NET 11+, <see cref="SignalAsync"/> sends exact POSIX signals via <c>SafeProcessHandle.Signal</c> and
/// exit monitoring uses <c>WaitForExitStatusAsync</c> to detect signal termination directly; earlier TFMs fall back
/// to <c>Process.Kill(entireProcessTree: true)</c> and <c>WaitForExitAsync</c>.
/// </remarks>
public sealed class LocalProcessHandle : IProcessHandle
{
    private const int DefaultMaxStderrTailLines = 64;
    private const int DefaultMaxStderrTailChars = 16 * 1024;
    private static readonly TimeSpan s_stderrDrainGrace = TimeSpan.FromSeconds(1);

    private readonly Process _process;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyList<string> _secretFiles;
    private readonly string? _secretsDirectory;
    private readonly Channel<TimestampedLine> _stdoutChannel;
    private readonly Channel<string> _stderrChannel;
    private readonly StderrTailBuffer _stderrTail;
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly CancellationTokenSource _exitCts = new();
    private readonly Task _stdoutPumpTask;
    private readonly Task _stderrPumpTask;
    private readonly Task<ProcessExitInfo> _exitTask;

    private int _signaled;
    private int _secretsCleaned;
    private int _disposed;

    internal LocalProcessHandle(
        Process process,
        TimeProvider timeProvider,
        IReadOnlyList<string> secretFiles,
        string? secretsDirectory)
    {
        _process = process;
        _timeProvider = timeProvider;
        _secretFiles = secretFiles;
        _secretsDirectory = secretsDirectory;
        ProcessId = process.Id;

        _stdoutChannel = Channel.CreateUnbounded<TimestampedLine>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _stderrChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _stderrTail = new StderrTailBuffer(DefaultMaxStderrTailLines, DefaultMaxStderrTailChars);

        _stdoutPumpTask = Task.Run(PumpStdoutAsync);
        _stderrPumpTask = Task.Run(PumpStderrAsync);
        _exitTask = Task.Run(MonitorExitAsync);
    }

    /// <inheritdoc />
    public int ProcessId { get; }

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

            await stdin.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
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
    public Task SignalAsync(ProcessSignal signal, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        Interlocked.Exchange(ref _signaled, 1);

#if NET11_0_OR_GREATER
        if (OperatingSystem.IsWindows())
        {
            if (signal is ProcessSignal.Kill or ProcessSignal.Terminate)
            {
                TryKillProcessTree();
            }

            return Task.CompletedTask;
        }

        PosixSignal posixSignal = signal switch
        {
            ProcessSignal.Interrupt => PosixSignal.SIGINT,
            ProcessSignal.Terminate => PosixSignal.SIGTERM,
            ProcessSignal.Kill => PosixSignal.SIGKILL,
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, "Unsupported process signal."),
        };

        try
        {
            _ = _process.SafeHandle.Signal(posixSignal);
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
#else
        if (signal is ProcessSignal.Kill or ProcessSignal.Terminate)
        {
            TryKillProcessTree();
        }
#endif

        return Task.CompletedTask;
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
                TryKillProcessTree();
            }

            await _pumpCts.CancelAsync().ConfigureAwait(false);
            // These background pumps are started on the ThreadPool in the constructor and never capture a SynchronizationContext.
#pragma warning disable VSTHRD003
            await _stdoutPumpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _stderrPumpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)_exitTask.WaitAsync(s_stderrDrainGrace)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            await _exitCts.CancelAsync().ConfigureAwait(false);
            await ((Task)_exitTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore VSTHRD003
        }
        finally
        {
            DisposeStreamQuietly(() => _process.StandardInput.Dispose());
            DisposeStreamQuietly(() => _process.StandardOutput.Dispose());
            DisposeStreamQuietly(() => _process.StandardError.Dispose());

            _process.Dispose();
            _stdinLock.Dispose();
            _pumpCts.Dispose();
            _exitCts.Dispose();
            CleanupSecrets();
        }
    }

    private async Task PumpStdoutAsync()
    {
        Exception? fault = null;
        try
        {
            Utf8LinePipeReader reader = new(_process.StandardOutput.BaseStream, _timeProvider);
            await foreach (TimestampedLine line in reader.ReadLinesAsync(_pumpCts.Token).ConfigureAwait(false))
            {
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
            StreamReader reader = _process.StandardError;
            while (true)
            {
                string? line = await reader.ReadLineAsync(_pumpCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                _stderrTail.Append(line);
                await _stderrChannel.Writer.WriteAsync(line, _pumpCts.Token).ConfigureAwait(false);
            }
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
        int? exitCode = null;
        bool wasSignaled = false;

        try
        {
#if NET11_0_OR_GREATER
            ProcessExitStatus status = await _process.WaitForExitStatusAsync(_exitCts.Token).ConfigureAwait(false);
            exitCode = status.ExitCode;
            wasSignaled = status.Signal is not null || Volatile.Read(ref _signaled) != 0;
#else
            await _process.WaitForExitAsync(_exitCts.Token).ConfigureAwait(false);
            exitCode = _process.ExitCode;
            wasSignaled = Volatile.Read(ref _signaled) != 0;
#endif
        }
        catch (OperationCanceledException) when (_exitCts.IsCancellationRequested)
        {
            wasSignaled = true;
        }
        catch (InvalidOperationException)
        {
            wasSignaled = Volatile.Read(ref _signaled) != 0;
        }

        // Allow bounded time for stderr drain so StderrTail captures final error output
        // without hanging indefinitely if a descendant retains the pipe write end.
        await _stderrPumpTask.WaitAsync(s_stderrDrainGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        CleanupSecrets();

        ProcessExitReason reason = ClassifyExitReason(exitCode, wasSignaled);
        return new ProcessExitInfo(exitCode, reason, _stderrTail.GetText());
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
        catch (System.ComponentModel.Win32Exception)
        {
            // Best-effort termination during teardown.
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

    private static ProcessExitReason ClassifyExitReason(int? exitCode, bool wasSignaled)
    {
        if (exitCode == 0 && !wasSignaled)
        {
            return ProcessExitReason.Normal;
        }

        if (wasSignaled)
        {
            return ProcessExitReason.Signaled;
        }

        if (exitCode == 137)
        {
            return ProcessExitReason.Oom;
        }

        return ProcessExitReason.NonZeroExit;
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
