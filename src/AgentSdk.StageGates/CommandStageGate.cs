using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.StageGates;

/// <summary>
/// Executes a pinned executable via <see cref="IProcessHost"/> in the candidate working directory
/// and parses compiler/MSBuild diagnostics into structured <see cref="GateFinding"/> records.
/// </summary>
/// <remarks>
/// Drains stdout and stderr concurrently to avoid pipe deadlocks. If the command exits non-zero
/// without emitting any <c>error</c> diagnostic line, a synthetic <c>command.exit</c> error finding
/// is appended so failure verdicts always explain why the gate failed.
/// </remarks>
public sealed partial class CommandStageGate : IStageGate
{
    private readonly IProcessHost _processHost;
    private readonly string _executablePath;
    private readonly string[] _arguments;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly TimeProvider _timeProvider;
    private readonly ulong _agentEpoch;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="processHost">Process host used to launch the command without direct process APIs.</param>
    /// <param name="executablePath">Pinned executable path or command name.</param>
    /// <param name="arguments">Discrete command-line arguments.</param>
    /// <param name="environment">Optional clean environment dictionary passed to the command.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    /// <param name="agentEpoch">Optional epoch identifier attached to the process launch request.</param>
    public CommandStageGate(
        string name,
        IProcessHost processHost,
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeProvider? timeProvider = null,
        ulong agentEpoch = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(processHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);

        Name = name;
        _processHost = processHost;
        _executablePath = executablePath;
        _arguments = [.. arguments];
        _environment = environment is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(environment, StringComparer.Ordinal);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _agentEpoch = agentEpoch;
    }

    /// <inheritdoc />
    public string Name { get; }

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

        ProcessLaunchRequest request = new(sessionId, _agentEpoch, plan);
        IProcessHandle handle = await _processHost.LaunchAsync(request, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable _ = handle.ConfigureAwait(false);

        StringBuilder stdoutBuilder = new();
        StringBuilder stderrBuilder = new();

        // Drain stdout and stderr concurrently before waiting on completion to prevent pipe deadlocks.
        Task stdoutTask = DrainStdoutAsync(handle, stdoutBuilder, ct);
        Task stderrTask = DrainStderrAsync(handle, stderrBuilder, ct);

        ProcessExitInfo exitInfo = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        return BuildVerdict(stdoutBuilder.ToString(), stderrBuilder.ToString(), exitInfo, startTimestamp);
    }

    private GateVerdict BuildVerdict(
        string stdout,
        string stderr,
        ProcessExitInfo exitInfo,
        long startTimestamp)
    {
        List<GateFinding> findings = [];
        ParseDiagnosticsInto(stdout, findings);
        ParseDiagnosticsInto(stderr, findings);

        bool succeeded = exitInfo.Reason == ProcessExitReason.Normal && exitInfo.ExitCode == 0;
        if (succeeded)
        {
            return new GateVerdict(
                Name,
                GateStatus.Passed,
                findings,
                GetElapsedMs(startTimestamp),
                $"Command '{_executablePath}' exited with code 0.");
        }

        if (!findings.Any(static f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase)))
        {
            string message = !string.IsNullOrWhiteSpace(exitInfo.StderrTail)
                ? exitInfo.StderrTail.Trim()
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Command '{_executablePath}' failed with exit code {exitInfo.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} ({exitInfo.Reason}).");

            findings.Add(new GateFinding("command.exit", "error", null, null, message));
        }

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Command '{_executablePath}' exited with code {exitInfo.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} ({exitInfo.Reason}).");

        return new GateVerdict(
            Name,
            GateStatus.FailedRetryable,
            findings,
            GetElapsedMs(startTimestamp),
            summary);
    }

    /// <summary>
    /// Parses MSBuild and compiler diagnostic lines from command output into structured findings.
    /// </summary>
    /// <param name="text">Raw stdout or stderr text emitted by the command.</param>
    /// <returns>The parsed findings in encounter order.</returns>
    public static IReadOnlyList<GateFinding> ParseDiagnostics(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        List<GateFinding> findings = [];
        ParseDiagnosticsInto(text, findings);
        return findings;
    }

    private static async Task DrainStdoutAsync(
        IProcessHandle handle,
        StringBuilder builder,
        CancellationToken ct)
    {
        await foreach (TimestampedLine line in handle.ReadLinesAsync(0, ct).ConfigureAwait(false))
        {
            builder.AppendLine(Encoding.UTF8.GetString(line.Payload.Span));
        }
    }

    private static async Task DrainStderrAsync(
        IProcessHandle handle,
        StringBuilder builder,
        CancellationToken ct)
    {
        await foreach (string line in handle.ReadStderrAsync(ct).ConfigureAwait(false))
        {
            builder.AppendLine(line);
        }
    }

    private static void ParseDiagnosticsInto(string text, List<GateFinding> findings)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0)
            {
                continue;
            }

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

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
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
