using System.Runtime.CompilerServices;
using System.Text;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Testing;

/// <summary>
/// Deterministic in-memory <see cref="IProcessHandle"/> implementation supporting scripted output,
/// replay via <c>afterLine</c>, stdin-to-stdout responders, signal recording, and controlled exit.
/// </summary>
public sealed class ScriptedProcessHandle : IProcessHandle
{
    private readonly FakeProcessSessionScript _script;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<TimestampedLine> _stdoutLines = [];
    private readonly List<string> _stderrLines = [];
    private readonly List<ReadOnlyMemory<byte>> _writtenLines = [];
    private readonly List<ProcessSignal> _recordedSignals = [];
    private readonly TaskCompletionSource<ProcessExitInfo> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetimeCts = new();

    private TaskCompletionSource _stdoutAvailable = NewSignal();
    private TaskCompletionSource _stderrAvailable = NewSignal();
    private bool _streamsCompleted;
    private ulong _nextLineNumber;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScriptedProcessHandle"/> class.
    /// </summary>
    /// <param name="processId">The simulated process identifier.</param>
    /// <param name="script">The scripted behavior definition.</param>
    /// <param name="timeProvider">Optional clock used for line timestamps and simulated exit delay.</param>
    public ScriptedProcessHandle(
        int processId,
        FakeProcessSessionScript script,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(script);

        ProcessId = processId;
        _script = script;
        _timeProvider = timeProvider ?? TimeProvider.System;

        foreach (ReadOnlyMemory<byte> line in script.InitialStdoutLines)
        {
            EnqueueStdoutLine(line);
        }

        foreach (string line in script.InitialStderrLines)
        {
            EnqueueStderrLine(line);
        }

        if (script.ExitAfterInitialOutput)
        {
            if (script.ExitDelay is { } delay && delay > TimeSpan.Zero)
            {
                _ = CompleteAfterDelayAsync(delay);
            }
            else
            {
                Complete(script.ExitCode, script.ExitReason, script.StderrTail);
            }
        }
    }

    /// <inheritdoc />
    public int ProcessId { get; }

    /// <summary>Gets a snapshot of all lines written to stdin.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> WrittenLines
    {
        get
        {
            lock (_gate)
            {
                return [.. _writtenLines];
            }
        }
    }

    /// <summary>Gets a snapshot of all signals delivered via <see cref="SignalAsync"/>.</summary>
    public IReadOnlyList<ProcessSignal> RecordedSignals
    {
        get
        {
            lock (_gate)
            {
                return [.. _recordedSignals];
            }
        }
    }

    /// <summary>Gets a value indicating whether this handle has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Appends a UTF-8 stdout line with the next monotonic 1-based line number.
    /// </summary>
    /// <param name="line">UTF-8 bytes excluding trailing newline.</param>
    public void EnqueueStdoutLine(ReadOnlyMemory<byte> line)
    {
        ReadOnlyMemory<byte> owned = line.IsEmpty ? ReadOnlyMemory<byte>.Empty : line.ToArray();
        TaskCompletionSource toSignal;

        lock (_gate)
        {
            _nextLineNumber++;
            _stdoutLines.Add(new TimestampedLine(_nextLineNumber, _timeProvider.GetUtcNow(), owned));
            toSignal = _stdoutAvailable;
            _stdoutAvailable = NewSignal();
        }

        toSignal.TrySetResult();
    }

    /// <summary>
    /// Appends a text stdout line encoded as UTF-8.
    /// </summary>
    /// <param name="line">Line text excluding trailing newline.</param>
    public void EnqueueStdoutLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        EnqueueStdoutLine(Encoding.UTF8.GetBytes(line));
    }

    /// <summary>
    /// Appends a stderr line.
    /// </summary>
    /// <param name="line">The stderr text line.</param>
    public void EnqueueStderrLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        TaskCompletionSource toSignal;

        lock (_gate)
        {
            _stderrLines.Add(line);
            toSignal = _stderrAvailable;
            _stderrAvailable = NewSignal();
        }

        toSignal.TrySetResult();
    }

    /// <summary>
    /// Completes stdout/stderr streams and resolves <see cref="WaitForExitAsync"/> with the given exit info.
    /// </summary>
    /// <param name="exitCode">The exit code to report.</param>
    /// <param name="reason">The classified exit reason.</param>
    /// <param name="stderrTail">Optional explicit stderr tail override.</param>
    public void Complete(
        int? exitCode = 0,
        ProcessExitReason reason = ProcessExitReason.Normal,
        string? stderrTail = null)
    {
        TaskCompletionSource stdoutSignal;
        TaskCompletionSource stderrSignal;
        string resolvedTail;

        lock (_gate)
        {
            if (_streamsCompleted)
            {
                return;
            }

            _streamsCompleted = true;
            stdoutSignal = _stdoutAvailable;
            stderrSignal = _stderrAvailable;
            resolvedTail = stderrTail ?? string.Join('\n', _stderrLines);
        }

        stdoutSignal.TrySetResult();
        stderrSignal.TrySetResult();
        _exitTcs.TrySetResult(new ProcessExitInfo(exitCode, reason, resolvedTail));
    }

    /// <inheritdoc />
    public async ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ReadOnlyMemory<byte> copy = line.IsEmpty ? ReadOnlyMemory<byte>.Empty : line.ToArray();

        lock (_gate)
        {
            _writtenLines.Add(copy);
        }

        if (_script.StdinResponder is not null)
        {
            IReadOnlyList<ReadOnlyMemory<byte>> responses = await _script
                .StdinResponder(copy, ct)
                .ConfigureAwait(false);

            foreach (ReadOnlyMemory<byte> response in responses)
            {
                EnqueueStdoutLine(response);
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TimestampedLine> ReadLinesAsync(
        ulong afterLine = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        int index = 0;

        while (true)
        {
            TimestampedLine? next = null;
            Task? waitTask = null;
            bool done = false;

            lock (_gate)
            {
                while (index < _stdoutLines.Count && _stdoutLines[index].LineNumber <= afterLine)
                {
                    index++;
                }

                if (index < _stdoutLines.Count)
                {
                    next = _stdoutLines[index];
                    index++;
                }
                else if (_streamsCompleted)
                {
                    done = true;
                }
                else
                {
                    waitTask = _stdoutAvailable.Task;
                }
            }

            if (next is not null)
            {
                yield return next.Value;
                continue;
            }

            if (done)
            {
                yield break;
            }

            await waitTask!.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> ReadStderrAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        int index = 0;

        while (true)
        {
            string? next = null;
            Task? waitTask = null;
            bool done = false;

            lock (_gate)
            {
                if (index < _stderrLines.Count)
                {
                    next = _stderrLines[index];
                    index++;
                }
                else if (_streamsCompleted)
                {
                    done = true;
                }
                else
                {
                    waitTask = _stderrAvailable.Task;
                }
            }

            if (next is not null)
            {
                yield return next;
                continue;
            }

            if (done)
            {
                yield break;
            }

            await waitTask!.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task SignalAsync(ProcessSignal signal, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _recordedSignals.Add(signal);
        }

        if (_script.CompleteOnSignal && signal is ProcessSignal.Terminate or ProcessSignal.Kill)
        {
            Complete(exitCode: null, ProcessExitReason.Signaled, _script.StderrTail);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default)
    {
        return _exitTcs.Task.WaitAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        Complete(_script.ExitCode, _script.ExitReason, _script.StderrTail);
        _lifetimeCts.Dispose();
    }

    private async Task CompleteAfterDelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _timeProvider, _lifetimeCts.Token).ConfigureAwait(false);
            Complete(_script.ExitCode, _script.ExitReason, _script.StderrTail);
        }
        catch (OperationCanceledException)
        {
            // Completed early via signal or dispose.
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
