using System.Globalization;
using AgentSdk.Abstractions.Security;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Executes declarative <see cref="SkillStatusProbe"/> argv definitions directly via an injectable
/// <see cref="ICommandProbeRunner"/> or delegate (no shell interpolation), enforcing strict timeouts,
/// output truncation caps, and <see cref="SecretRedactor"/> scrubbing.
/// </summary>
public sealed class SkillStatusProbeRunner
{
    /// <summary>Default maximum captured output length in characters per probe.</summary>
    public const int DefaultMaxOutputChars = 1024;

    /// <summary>Default execution timeout applied to each probe.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private const string TruncationSuffix = "...[truncated]";

    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Stdout)>> _runner;
    private readonly TimeSpan _defaultTimeout;
    private readonly int _maxOutputChars;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="SkillStatusProbeRunner"/> backed by an <see cref="ICommandProbeRunner"/>.
    /// </summary>
    /// <param name="runner">Command runner executing argv arrays directly without a shell.</param>
    public SkillStatusProbeRunner(ICommandProbeRunner runner)
        : this(
            (exe, args, ct) => (runner ?? throw new ArgumentNullException(nameof(runner))).RunAsync(exe, args, ct))
    {
        ArgumentNullException.ThrowIfNull(runner);
    }

    /// <summary>
    /// Initializes a new <see cref="SkillStatusProbeRunner"/> backed by a command runner delegate.
    /// </summary>
    /// <param name="commandRunner">Delegate executing <c>(executable, args, ct)</c> directly without a shell.</param>
    /// <param name="defaultTimeout">Optional per-probe timeout; defaults to <see cref="DefaultTimeout"/>.</param>
    /// <param name="maxOutputChars">Maximum characters returned per probe after redaction.</param>
    /// <param name="timeProvider">Optional time provider controlling probe timeouts.</param>
    public SkillStatusProbeRunner(
        Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Stdout)>> commandRunner,
        TimeSpan? defaultTimeout = null,
        int maxOutputChars = DefaultMaxOutputChars,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputChars);

        TimeSpan resolvedTimeout = defaultTimeout ?? DefaultTimeout;
        if (resolvedTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), resolvedTimeout, "Timeout must be positive.");
        }

        _runner = commandRunner;
        _defaultTimeout = resolvedTimeout;
        _maxOutputChars = maxOutputChars;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Executes a single <see cref="SkillStatusProbe"/> directly using its argv array.
    /// </summary>
    /// <param name="probe">Declarative probe definition to execute.</param>
    /// <param name="timeout">Optional timeout override for this invocation.</param>
    /// <param name="ct">Caller cancellation token.</param>
    /// <returns>The scrubbed, bounded <see cref="ProbeResult"/>.</returns>
    public async Task<ProbeResult> RunAsync(
        SkillStatusProbe probe,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probe);

        string? validationError = ValidateProbe(probe);
        if (validationError is not null)
        {
            return new ProbeResult(probe.Name, Succeeded: false, ExitCode: null, validationError);
        }

        TimeSpan effectiveTimeout = timeout ?? _defaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), effectiveTimeout, "Timeout must be positive.");
        }

        string[] argv = CopyArgs(probe.Args);
        return await ExecuteBoundedAsync(probe.Name, probe.Executable, argv, effectiveTimeout, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Executes multiple <see cref="SkillStatusProbe"/> definitions and returns results sorted by probe name.
    /// </summary>
    /// <param name="probes">Probes to execute.</param>
    /// <param name="timeout">Optional per-probe timeout override.</param>
    /// <param name="ct">Caller cancellation token.</param>
    /// <returns>Results ordered deterministically with <see cref="StringComparer.Ordinal"/>.</returns>
    public async Task<IReadOnlyList<ProbeResult>> RunAllAsync(
        IReadOnlyList<SkillStatusProbe> probes,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probes);

        List<SkillStatusProbe> sorted = [.. probes];
        sorted.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        List<ProbeResult> results = new(sorted.Count);
        foreach (SkillStatusProbe probe in sorted)
        {
            ct.ThrowIfCancellationRequested();
            ProbeResult result = await RunAsync(probe, timeout, ct).ConfigureAwait(false);
            results.Add(result);
        }

        return results;
    }

    private async Task<ProbeResult> ExecuteBoundedAsync(
        string probeName,
        string executable,
        string[] argv,
        TimeSpan effectiveTimeout,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = new(effectiveTimeout, _timeProvider);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using CancellationTokenSource delayCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            Task<(int ExitCode, string Stdout)> runTask = _runner(executable, argv, linkedCts.Token);
            Task delayTask = Task.Delay(effectiveTimeout, _timeProvider, delayCancel.Token);
            Task completed = await Task.WhenAny(runTask, delayTask).ConfigureAwait(false);

            if (completed != runTask)
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
                ObserveAbandonedFault(runTask);
                ct.ThrowIfCancellationRequested();
                return TimeoutResult(probeName, effectiveTimeout);
            }

            await delayCancel.CancelAsync().ConfigureAwait(false);
            (int exitCode, string stdout) = await runTask.ConfigureAwait(false);
            (string safeOutput, bool truncated) = RedactAndTruncate(stdout);
            return new ProbeResult(probeName, exitCode == 0, exitCode, safeOutput, truncated);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return TimeoutResult(probeName, effectiveTimeout);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            (string safeError, bool truncated) = RedactAndTruncate(ex.Message);
            return new ProbeResult(probeName, Succeeded: false, ExitCode: null, safeError, truncated);
        }
    }

    private static string? ValidateProbe(SkillStatusProbe probe)
    {
        if (string.IsNullOrWhiteSpace(probe.Name))
        {
            return "Probe name must not be empty.";
        }

        if (string.IsNullOrWhiteSpace(probe.Executable) || probe.Executable.Contains('\0', StringComparison.Ordinal))
        {
            return "Probe executable is empty or contains invalid characters.";
        }

        for (int i = 0; i < probe.Args.Count; i++)
        {
            string? arg = probe.Args[i];
            if (arg is null || arg.Contains('\0', StringComparison.Ordinal))
            {
                return "Probe argument is null or contains invalid characters.";
            }
        }

        return null;
    }

    private static string[] CopyArgs(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return [];
        }

        string[] copy = new string[args.Count];
        for (int i = 0; i < args.Count; i++)
        {
            copy[i] = args[i];
        }

        return copy;
    }

    private (string Output, bool WasTruncated) RedactAndTruncate(string? raw)
    {
        string redacted = SecretRedactor.Redact(raw);
        if (redacted.Length <= _maxOutputChars)
        {
            return (redacted, false);
        }

        if (_maxOutputChars <= TruncationSuffix.Length)
        {
            return (redacted[.._maxOutputChars], true);
        }

        int keep = _maxOutputChars - TruncationSuffix.Length;
        return (string.Concat(redacted.AsSpan(0, keep), TruncationSuffix), true);
    }

    private static ProbeResult TimeoutResult(string probeName, TimeSpan timeout) =>
        new(
            probeName,
            Succeeded: false,
            ExitCode: null,
            string.Create(CultureInfo.InvariantCulture, $"Probe timed out after {timeout.TotalMilliseconds:0}ms."),
            WasTruncated: false,
            TimedOut: true);

    private static void ObserveAbandonedFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// Redacted and bounded result returned by <see cref="SkillStatusProbeRunner"/>.
    /// </summary>
    /// <param name="Name">Stable identifier matching <see cref="SkillStatusProbe.Name"/>.</param>
    /// <param name="Succeeded">Whether the probe completed within timeout and exited with code <c>0</c>.</param>
    /// <param name="ExitCode">Process exit code, or <see langword="null"/> on timeout or failure to launch.</param>
    /// <param name="Output">Redacted and length-capped output or diagnostic text.</param>
    /// <param name="WasTruncated">Whether output was truncated to fit the configured cap.</param>
    /// <param name="TimedOut">Whether probe execution timed out.</param>
    public sealed record ProbeResult(
        string Name,
        bool Succeeded,
        int? ExitCode,
        string Output,
        bool WasTruncated = false,
        bool TimedOut = false);
}
