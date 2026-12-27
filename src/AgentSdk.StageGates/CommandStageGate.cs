using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.StageGates;

/// <summary>
/// Executes a pinned executable via <see cref="IProcessHost"/> in the candidate working directory
/// and parses compiler/MSBuild diagnostics into structured <see cref="GateFinding"/> records.
/// </summary>
/// <remarks>
/// Drains stdout and stderr concurrently with bounded accumulation to avoid pipe deadlocks and
/// unbounded memory growth, enforces a configurable timeout, and redacts secrets from all output
/// and findings. If the command exits non-zero without emitting any <c>error</c> diagnostic line,
/// a synthetic <c>command.exit</c> error finding is appended so failure verdicts always explain why
/// the gate failed.
/// </remarks>
public sealed partial class CommandStageGate : IStageGate
{
    /// <summary>
    /// Default maximum combined stdout and stderr bytes retained for diagnostic parsing (4 MiB).
    /// </summary>
    public const int DefaultMaxOutputBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Default maximum wall-clock duration allowed for a command execution (5 minutes).
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private const int MaxReportedPerTestFinding = 20;

    private readonly IProcessHost _processHost;
    private readonly string _executablePath;
    private readonly string[] _arguments;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly TimeProvider _timeProvider;
    private readonly ulong _agentEpoch;
    private readonly int _maxOutputBytes;
    private readonly TimeSpan _timeout;
    private readonly bool _requireExecutedTests;
    private readonly bool _failOnSkippedSuites;
    private readonly string? _trxPath;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="processHost">Process host used to launch the command without direct process APIs.</param>
    /// <param name="executablePath">Pinned executable path or command name.</param>
    /// <param name="arguments">Discrete command-line arguments.</param>
    /// <param name="environment">Optional clean environment dictionary passed to the command.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement and timeout scheduling.</param>
    /// <param name="agentEpoch">Optional epoch identifier attached to the process launch request.</param>
    /// <param name="maxOutputBytes">Maximum combined stdout/stderr bytes retained in memory. Defaults to 4 MiB.</param>
    /// <param name="timeout">Optional execution timeout. Defaults to 5 minutes.</param>
    /// <param name="requireExecutedTests">
    /// Optional flag requiring at least one executed test when exit code is 0. When <see langword="null"/>,
    /// defaults to <see langword="true"/> when <paramref name="trxPath"/> is configured or the command is a
    /// recognized test runner invocation.
    /// </param>
    /// <param name="failOnSkippedSuites">
    /// Whether skipped tests or suites should produce error-severity findings and fail the gate.
    /// </param>
    /// <param name="trxPath">Optional path to a TRX XML results file produced by the command.</param>
    public CommandStageGate(
        string name,
        IProcessHost processHost,
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeProvider? timeProvider = null,
        ulong agentEpoch = 1,
        int maxOutputBytes = DefaultMaxOutputBytes,
        TimeSpan? timeout = null,
        bool? requireExecutedTests = null,
        bool failOnSkippedSuites = false,
        string? trxPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(processHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputBytes);

        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effectiveTimeout, TimeSpan.Zero, nameof(timeout));

        Name = name;
        _processHost = processHost;
        _executablePath = executablePath;
        _arguments = [.. arguments];
        _environment = environment is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(environment, StringComparer.Ordinal);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _agentEpoch = agentEpoch;
        _maxOutputBytes = maxOutputBytes;
        _timeout = effectiveTimeout;
        _trxPath = string.IsNullOrWhiteSpace(trxPath) ? null : trxPath;
        _failOnSkippedSuites = failOnSkippedSuites;
        _requireExecutedTests = requireExecutedTests
            ?? (_trxPath is not null || TestResultParser.IsTestCommand(_executablePath, _arguments));
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>Gets a value indicating whether exit code 0 requires at least one executed test.</summary>
    public bool RequireExecutedTests => _requireExecutedTests;

    /// <summary>Gets a value indicating whether skipped tests or suites fail the gate.</summary>
    public bool FailOnSkippedSuites => _failOnSkippedSuites;

    /// <summary>Gets the optional TRX XML result path read after command execution.</summary>
    public string? TrxPath => _trxPath;

    /// <inheritdoc />
    public async Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        long startTimestamp = _timeProvider.GetTimestamp();
        SessionId sessionId = context.SessionId ?? new SessionId($"gate-{Guid.NewGuid():N}");

        AgentLaunchPlan plan = new()
        {
            ExecutablePath = _executablePath,
            Arguments = _arguments,
            WorkingDirectory = context.WorkingDirectory,
            Environment = _environment,
        };

        using CancellationTokenSource timeoutCts = new(_timeout, _timeProvider);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        ProcessLaunchRequest request = new(sessionId, _agentEpoch, plan);
        try
        {
            IProcessHandle handle = await _processHost.LaunchAsync(request, linkedCts.Token).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable _ = handle.ConfigureAwait(false);

            BoundedOutputBuffer stdoutBuffer = new(_maxOutputBytes);
            BoundedOutputBuffer stderrBuffer = new(_maxOutputBytes);

            // Drain stdout and stderr concurrently before waiting on completion to prevent pipe deadlocks.
            Task stdoutTask = DrainStdoutAsync(handle, stdoutBuffer, linkedCts.Token);
            Task stderrTask = DrainStderrAsync(handle, stderrBuffer, linkedCts.Token);

            ProcessExitInfo exitInfo = await handle.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            bool wasTruncated = stdoutBuffer.Truncated || stderrBuffer.Truncated;
            string? trxContent = await TryReadTrxFileAsync(context.WorkingDirectory, linkedCts.Token).ConfigureAwait(false);
            return BuildVerdict(stdoutBuffer.ToString(), stderrBuffer.ToString(), trxContent, wasTruncated, exitInfo, startTimestamp);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            string message = string.Create(
                CultureInfo.InvariantCulture,
                $"Command '{_executablePath}' timed out after {_timeout.TotalSeconds:F1}s.");
            return new GateVerdict(
                Name,
                GateStatus.FailedRetryable,
                [new GateFinding("command.timeout", "error", null, null, message)],
                _timeProvider.GetElapsedMs(startTimestamp),
                message);
        }
    }

    private GateVerdict BuildVerdict(
        string stdout,
        string stderr,
        string? trxContent,
        bool wasTruncated,
        ProcessExitInfo exitInfo,
        long startTimestamp)
    {
        string redactedStdout = SecretRedactor.Redact(stdout);
        string redactedStderr = SecretRedactor.Redact(stderr);

        List<GateFinding> findings = [];
        ParseDiagnosticsInto(redactedStdout, findings);
        ParseDiagnosticsInto(redactedStderr, findings);

        if (wasTruncated)
        {
            findings.Add(new GateFinding(
                "command.output_truncated",
                "error",
                null,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Command output exceeded the {_maxOutputBytes}-byte capture limit and was truncated.")));
        }

        TestResultSummary? testSummary = TestResultParser.TryParse(stdout, stderr, trxContent);
        bool failedByTestPolicy = AppendTestResultFindings(testSummary, trxContent is not null, exitInfo, findings);

        bool processSucceeded = exitInfo.Reason == ProcessExitReason.Normal && exitInfo.ExitCode == 0;
        if (processSucceeded && !wasTruncated && !failedByTestPolicy)
        {
            return new GateVerdict(
                Name,
                GateStatus.Passed,
                findings,
                _timeProvider.GetElapsedMs(startTimestamp),
                $"Command '{_executablePath}' exited with code 0.");
        }

        return BuildFailureVerdict(exitInfo, wasTruncated, failedByTestPolicy, findings, startTimestamp);
    }

    private GateVerdict BuildFailureVerdict(
        ProcessExitInfo exitInfo,
        bool wasTruncated,
        bool failedByTestPolicy,
        List<GateFinding> findings,
        long startTimestamp)
    {
        bool processSucceeded = exitInfo.Reason == ProcessExitReason.Normal && exitInfo.ExitCode == 0;
        if (!processSucceeded && !findings.Any(static f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase)))
        {
            string redactedTail = SecretRedactor.Redact(exitInfo.StderrTail).Trim();
            string message = !string.IsNullOrEmpty(redactedTail)
                ? redactedTail
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Command '{_executablePath}' failed with exit code {exitInfo.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} ({exitInfo.Reason}).");

            findings.Add(new GateFinding("command.exit", "error", null, null, message));
        }

        string summary = wasTruncated && processSucceeded
            ? $"Command '{_executablePath}' output was truncated; failing closed."
            : failedByTestPolicy && processSucceeded
                ? $"Command '{_executablePath}' exited with code 0 but failed test-result verification."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Command '{_executablePath}' exited with code {exitInfo.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} ({exitInfo.Reason}).");

        return new GateVerdict(
            Name,
            GateStatus.FailedRetryable,
            findings,
            _timeProvider.GetElapsedMs(startTimestamp),
            summary);
    }

    private bool AppendTestResultFindings(
        TestResultSummary? testSummary,
        bool trxLoaded,
        ProcessExitInfo exitInfo,
        List<GateFinding> findings)
    {
        bool failedPolicy = false;
        bool processSucceeded = exitInfo.Reason == ProcessExitReason.Normal && exitInfo.ExitCode == 0;

        if (testSummary is not null)
        {
            if (testSummary.Failed > 0)
            {
                failedPolicy = true;
                AppendFailedTestFindings(testSummary, findings);
            }

            if (testSummary.Skipped > 0)
            {
                failedPolicy |= _failOnSkippedSuites;
                AppendSkippedTestFindings(testSummary, findings);
            }
        }

        if (_requireExecutedTests && processSucceeded && (testSummary is null || testSummary.Executed == 0))
        {
            failedPolicy = true;
            string reason = testSummary is null
                ? _trxPath is not null && !trxLoaded
                    ? $"Configured TRX result file '{_trxPath}' was missing or unreadable and no test summary was emitted."
                    : "No structured test results were found and RequireExecutedTests is enabled."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Test run reported 0 executed tests (format: {testSummary.Format}, total: {testSummary.Total}, skipped: {testSummary.Skipped}).");

            findings.Add(new GateFinding("test.zero_executed", "error", _trxPath, null, reason));
        }

        return failedPolicy;
    }

    private void AppendFailedTestFindings(TestResultSummary testSummary, List<GateFinding> findings)
    {
        int count = Math.Min(testSummary.FailedNames.Count, MaxReportedPerTestFinding);
        for (int i = 0; i < count; i++)
        {
            findings.Add(new GateFinding(
                "test.failed",
                "error",
                _trxPath,
                null,
                $"Failed test: {SecretRedactor.Redact(testSummary.FailedNames[i])}"));
        }

        if (count == 0 || testSummary.Failed > count)
        {
            findings.Add(new GateFinding(
                "test.failed",
                "error",
                _trxPath,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Test summary ({testSummary.Format}) reported {testSummary.Failed} failed test(s).")));
        }
    }

    private void AppendSkippedTestFindings(TestResultSummary testSummary, List<GateFinding> findings)
    {
        string severity = _failOnSkippedSuites ? "error" : "warning";
        int count = Math.Min(testSummary.SkippedNames.Count, MaxReportedPerTestFinding);
        for (int i = 0; i < count; i++)
        {
            findings.Add(new GateFinding(
                "test.skipped",
                severity,
                _trxPath,
                null,
                $"Skipped test or suite: {SecretRedactor.Redact(testSummary.SkippedNames[i])}"));
        }

        if (count == 0 || testSummary.Skipped > count)
        {
            findings.Add(new GateFinding(
                "test.skipped",
                severity,
                _trxPath,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Test summary ({testSummary.Format}) reported {testSummary.Skipped} skipped test(s)/suite(s).")));
        }
    }

    private async Task<string?> TryReadTrxFileAsync(string workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_trxPath))
        {
            return null;
        }

        string candidatePath;
        if (Path.IsPathRooted(_trxPath))
        {
            candidatePath = Path.GetFullPath(_trxPath);
        }
        else if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
            candidatePath = Path.GetFullPath(Path.Combine(root, _trxPath));
            if (!candidatePath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        try
        {
            FileInfo info = new(candidatePath);
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            return await File.ReadAllTextAsync(candidatePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses MSBuild and compiler diagnostic lines from command output into structured findings.
    /// </summary>
    /// <param name="text">Raw stdout or stderr text emitted by the command.</param>
    /// <returns>The parsed findings in encounter order, with secrets redacted.</returns>
    public static IReadOnlyList<GateFinding> ParseDiagnostics(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        List<GateFinding> findings = [];
        ParseDiagnosticsInto(SecretRedactor.Redact(text), findings);
        return findings;
    }

    private static async Task DrainStdoutAsync(
        IProcessHandle handle,
        BoundedOutputBuffer buffer,
        CancellationToken ct)
    {
        await foreach (TimestampedLine line in handle.ReadLinesAsync(0, ct).ConfigureAwait(false))
        {
            // Keep draining even after truncation so the child process pipe never blocks.
            if (!buffer.Truncated)
            {
                buffer.AppendUtf8Line(line.Payload.Span);
            }
        }
    }

    private static async Task DrainStderrAsync(
        IProcessHandle handle,
        BoundedOutputBuffer buffer,
        CancellationToken ct)
    {
        await foreach (string line in handle.ReadStderrAsync(ct).ConfigureAwait(false))
        {
            buffer.AppendLine(line);
        }
    }

    private static readonly SearchValues<string> DiagnosticPreFilter = SearchValues.Create(
        ["error", "warning"],
        StringComparison.OrdinalIgnoreCase);

    private static void ParseDiagnosticsInto(string text, List<GateFinding> findings)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (ReadOnlySpan<char> rawLine in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> trimmed = rawLine.Trim();
            if (trimmed.IsEmpty || !trimmed.ContainsAny(DiagnosticPreFilter))
            {
                continue;
            }

            string line = trimmed.ToString();
            Match match = LocationDiagnosticRegex().Match(line);
            if (match.Success)
            {
                string path = match.Groups["path"].Value.Trim();
                int? lineNumber = int.TryParse(
                    match.Groups["line"].Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsed)
                    ? parsed
                    : null;
                string severity = match.Groups["severity"].Value.ToLowerInvariant();
                string code = match.Groups["code"].Value;
                string message = match.Groups["message"].Value.Trim();

                findings.Add(new GateFinding(code, severity, path, lineNumber, message));
                continue;
            }

            Match toolMatch = ToolDiagnosticRegex().Match(line);
            if (toolMatch.Success)
            {
                string? path = toolMatch.Groups["path"].Success
                    ? toolMatch.Groups["path"].Value.Trim()
                    : null;
                if (string.IsNullOrEmpty(path))
                {
                    path = null;
                }

                string severity = toolMatch.Groups["severity"].Value.ToLowerInvariant();
                string code = toolMatch.Groups["code"].Value;
                string message = toolMatch.Groups["message"].Value.Trim();

                findings.Add(new GateFinding(code, severity, path, null, message));
            }
        }
    }

    private sealed class BoundedOutputBuffer(int maxBytes)
    {
        private readonly StringBuilder _builder = new();
        private long _bytesWritten;

        public bool Truncated { get; private set; }

        public void AppendUtf8Line(ReadOnlySpan<byte> utf8Line)
        {
            if (Truncated)
            {
                return;
            }

            int byteCount = utf8Line.Length + 1;
            if (_bytesWritten + byteCount > maxBytes)
            {
                Truncated = true;
                return;
            }

            _bytesWritten += byteCount;
            if (utf8Line.IsEmpty)
            {
                _builder.AppendLine();
                return;
            }

            int maxChars = Encoding.UTF8.GetMaxCharCount(utf8Line.Length);
            char[]? rented = maxChars > 256 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
            try
            {
                Span<char> dest = rented is null ? stackalloc char[256] : rented.AsSpan(0, maxChars);
                int charsWritten = Encoding.UTF8.GetChars(utf8Line, dest);
                _builder.Append(dest[..charsWritten]);
                _builder.AppendLine();
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<char>.Shared.Return(rented);
                }
            }
        }

        public void AppendLine(string line)
        {
            if (Truncated)
            {
                return;
            }

            int byteCount = Encoding.UTF8.GetByteCount(line) + 1;
            if (_bytesWritten + byteCount > maxBytes)
            {
                Truncated = true;
                return;
            }

            _bytesWritten += byteCount;
            _builder.AppendLine(line);
        }

        public override string ToString() => _builder.ToString();
    }

    [GeneratedRegex(
        @"^(?<path>.+?)\((?<line>\d+)(?:,\d+)?\):\s*(?<severity>error|warning)\s+(?<code>[A-Za-z0-9_.-]+):\s*(?<message>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex LocationDiagnosticRegex();

    [GeneratedRegex(
        @"^(?:(?<path>[^:\s][^:]*?)\s*:\s*)?(?<severity>error|warning)\s+(?<code>[A-Za-z0-9_.-]+):\s*(?<message>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ToolDiagnosticRegex();
}
