using System.Globalization;

namespace AgentSdk.StageGates;

/// <summary>
/// Evaluates whether a candidate change requires human sign-off or an undo window based on
/// the configured <see cref="HumanApprovalMode"/> and <see cref="RiskTriggerPolicy"/>.
/// </summary>
/// <remarks>
/// Unrecognized <see cref="HumanApprovalMode"/> values fail closed with
/// <see cref="GateStatus.FailedTerminal"/>. <see cref="HumanApprovalMode.UndoWindow"/> returns
/// <see cref="GateStatus.AwaitingHuman"/> carrying the calculated UTC release timestamp.
/// </remarks>
public sealed class HumanApprovalStageGate : IStageGate
{
    private readonly HumanApprovalMode _mode;
    private readonly RiskTriggerPolicy _policy;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="HumanApprovalStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="mode">Human approval policy mode.</param>
    /// <param name="policy">Optional risk-trigger policy (defaults are used when omitted).</param>
    /// <param name="timeProvider">Optional time provider used for duration and undo-window timestamps.</param>
    public HumanApprovalStageGate(
        string name,
        HumanApprovalMode mode,
        RiskTriggerPolicy? policy = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Name = name;
        _mode = mode;
        _policy = policy ?? new RiskTriggerPolicy();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        long startTimestamp = _timeProvider.GetTimestamp();

        GateVerdict verdict = _mode switch
        {
            HumanApprovalMode.AutoApprove => new GateVerdict(
                Name,
                GateStatus.Passed,
                [],
                GetElapsedMs(startTimestamp),
                "Auto-approved by gate policy."),

            HumanApprovalMode.AlwaysAsk => new GateVerdict(
                Name,
                GateStatus.AwaitingHuman,
                [new GateFinding("human.approval_required", "warning", null, null, "Explicit human approval is required before advancing.")],
                GetElapsedMs(startTimestamp),
                "Awaiting human approval (AlwaysAsk mode)."),

            HumanApprovalMode.UndoWindow => CreateUndoWindowVerdict(startTimestamp),

            HumanApprovalMode.AskOnRiskTrigger => EvaluateRiskTriggers(context, startTimestamp),

            _ => new GateVerdict(
                Name,
                GateStatus.FailedTerminal,
                [new GateFinding("human.invalid_mode", "error", null, null, string.Create(CultureInfo.InvariantCulture, $"Unsupported HumanApprovalMode value '{_mode}'."))],
                GetElapsedMs(startTimestamp),
                "Unsupported human approval mode."),
        };

        return Task.FromResult(verdict);
    }

    private GateVerdict CreateUndoWindowVerdict(long startTimestamp)
    {
        DateTimeOffset releaseAtUtc = _timeProvider.GetUtcNow() + _policy.UndoWindowDuration;
        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"Action held for a {_policy.UndoWindowDuration.TotalSeconds:0.##}s undo window (eligible at {releaseAtUtc:O}).");

        return new GateVerdict(
            Name,
            GateStatus.AwaitingHuman,
            [new GateFinding("human.undo_window", "warning", null, null, message)],
            GetElapsedMs(startTimestamp),
            message);
    }

    private GateVerdict EvaluateRiskTriggers(StageGateContext context, long startTimestamp)
    {
        List<GateFinding> findings = [];
        HashSet<string> changedPaths = CollectInitialPaths(context.ChangedPaths);
        int changedLines = string.IsNullOrEmpty(context.CandidateDiffText)
            ? 0
            : CountChangedLinesAndDiscoverPaths(context.CandidateDiffText, changedPaths);

        AddThresholdFindings(changedPaths.Count, changedLines, findings);
        AddRiskyPathFindings(changedPaths, findings);

        if (findings.Count == 0)
        {
            return new GateVerdict(
                Name,
                GateStatus.Passed,
                [],
                GetElapsedMs(startTimestamp),
                "No risk triggers matched; auto-approved.");
        }

        return new GateVerdict(
            Name,
            GateStatus.AwaitingHuman,
            findings,
            GetElapsedMs(startTimestamp),
            string.Create(CultureInfo.InvariantCulture, $"Escalated to human approval ({findings.Count} risk trigger(s) fired)."));
    }

    private static HashSet<string> CollectInitialPaths(IReadOnlyList<string> paths)
    {
        HashSet<string> changedPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                changedPaths.Add(GlobMatcher.NormalizePath(path));
            }
        }

        return changedPaths;
    }

    private void AddThresholdFindings(int fileCount, int lineCount, List<GateFinding> findings)
    {
        if (fileCount > _policy.MaxChangedFiles)
        {
            findings.Add(new GateFinding(
                "risk.file_count",
                "warning",
                null,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Change touches {fileCount} file(s), exceeding threshold {_policy.MaxChangedFiles}.")));
        }

        if (lineCount > _policy.MaxChangedLines)
        {
            findings.Add(new GateFinding(
                "risk.line_count",
                "warning",
                null,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Diff changes {lineCount} line(s), exceeding threshold {_policy.MaxChangedLines}.")));
        }
    }

    private void AddRiskyPathFindings(HashSet<string> changedPaths, List<GateFinding> findings)
    {
        if (_policy.RiskyPathGlobs.Count == 0)
        {
            return;
        }

        foreach (string path in changedPaths)
        {
            if (GlobMatcher.IsMatchAny(path, _policy.RiskyPathGlobs, out string? matchedGlob))
            {
                findings.Add(new GateFinding(
                    "risk.path",
                    "warning",
                    path,
                    null,
                    $"Changed path '{path}' matches high-risk glob '{matchedGlob}'."));
            }
        }
    }

    private static int CountChangedLinesAndDiscoverPaths(string diffText, HashSet<string> changedPaths)
    {
        int changedLines = 0;
        foreach (ReadOnlySpan<char> line in diffText.AsSpan().EnumerateLines())
        {
            if (UnifiedDiffScanner.TryParseGitHeader(line, out _, out string? gitNewPath))
            {
                if (gitNewPath is not null)
                {
                    changedPaths.Add(gitNewPath);
                }

                continue;
            }

            if (UnifiedDiffScanner.TryParseOldFileHeader(line, out _)
                || UnifiedDiffScanner.IsDeletedFileMode(line)
                || UnifiedDiffScanner.IsHunkHeader(line))
            {
                continue;
            }

            if (UnifiedDiffScanner.TryParseNewFileHeader(line, out string? newPath, out _))
            {
                if (newPath is not null)
                {
                    changedPaths.Add(newPath);
                }

                continue;
            }

            if (line.StartsWith('+') || line.StartsWith('-'))
            {
                changedLines++;
            }
        }

        return changedLines;
    }

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }
}
