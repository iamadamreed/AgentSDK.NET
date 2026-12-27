using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentSdk.StageGates;

/// <summary>
/// Inspects changed paths and unified diff text to block protected-path edits, high-confidence
/// secret literals, suppression/skip ratchet growth, deleted test files, and unsafe disk file types.
/// </summary>
/// <remarks>
/// <para>
/// <b>Fail-closed severity classification:</b> protected-path and unsafe-file-type violations return
/// <see cref="GateStatus.FailedTerminal"/>; leaked secret literals, oversized diffs/lines, deleted
/// <c>*Tests.cs</c> files, and net positive suppression/skip growth (<c>added - removed &gt; 0</c>)
/// return <see cref="GateStatus.FailedRetryable"/> so a builder can remediate them.
/// </para>
/// <para>
/// Secret scanning runs exclusively on added (<c>+</c>) diff lines using streaming
/// <see cref="MemoryExtensions.EnumerateLines(ReadOnlySpan{char})"/> iteration and non-backtracking regular expressions.
/// </para>
/// </remarks>
public sealed partial class DiffRatchetStageGate : IStageGate
{
    /// <summary>
    /// Default maximum diff text size in UTF-8 bytes (16 MiB).
    /// </summary>
    public const int DefaultMaxDiffBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Default maximum single diff line length in characters (64 KiB).
    /// </summary>
    public const int DefaultMaxLineChars = 64 * 1024;

    private readonly string[] _protectedPaths;
    private readonly bool _rejectSuppressionGrowth;
    private readonly bool _rejectDeletedTests;
    private readonly bool _rejectSecrets;
    private readonly bool _allowEmptyDiff;
    private readonly bool _rejectTestIntegrity;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxDiffBytes;
    private readonly int _maxLineChars;

    /// <summary>
    /// Initializes a new instance of the <see cref="DiffRatchetStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="protectedPaths">Glob patterns identifying protected paths that must not be modified.</param>
    /// <param name="rejectSuppressionGrowth">Whether to reject net added warning suppressions or skipped tests per file and family.</param>
    /// <param name="rejectDeletedTests">Whether to reject deleted or moved-out test files.</param>
    /// <param name="rejectSecrets">Whether to reject high-confidence secret literals on added lines.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    /// <param name="maxDiffBytes">Maximum diff payload size in UTF-8 bytes. Defaults to 16 MiB.</param>
    /// <param name="maxLineChars">Maximum line length in characters before failing closed. Defaults to 64 Ki characters.</param>
    /// <param name="allowEmptyDiff">
    /// Whether empty or whitespace-only <see cref="StageGateContext.CandidateDiffText"/> is allowed.
    /// Defaults to <see langword="true"/> to preserve callers that supply only <see cref="StageGateContext.ChangedPaths"/>;
    /// set to <see langword="false"/> to fail closed on missing diffs.
    /// </param>
    /// <param name="rejectTestIntegrity">
    /// Whether to enforce <c>assert-nothing</c>, <c>mock-replaces-unit</c>, and <c>.gitattributes</c> diff-hiding rules.
    /// </param>
    public DiffRatchetStageGate(
        string name = "diff-ratchet",
        IReadOnlyList<string>? protectedPaths = null,
        bool rejectSuppressionGrowth = true,
        bool rejectDeletedTests = true,
        bool rejectSecrets = true,
        TimeProvider? timeProvider = null,
        int maxDiffBytes = DefaultMaxDiffBytes,
        int maxLineChars = DefaultMaxLineChars,
        bool allowEmptyDiff = true,
        bool rejectTestIntegrity = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDiffBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineChars);

        Name = name;
        _protectedPaths = protectedPaths is null ? [] : [.. protectedPaths];
        _rejectSuppressionGrowth = rejectSuppressionGrowth;
        _rejectDeletedTests = rejectDeletedTests;
        _rejectSecrets = rejectSecrets;
        _allowEmptyDiff = allowEmptyDiff;
        _rejectTestIntegrity = rejectTestIntegrity;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxDiffBytes = maxDiffBytes;
        _maxLineChars = maxLineChars;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>Gets a value indicating whether empty or missing diff text is allowed.</summary>
    public bool AllowEmptyDiff => _allowEmptyDiff;

    /// <inheritdoc />
    public Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        long startTimestamp = _timeProvider.GetTimestamp();
        List<GateFinding> findings = [];
        bool hasTerminalFinding = false;

        HashSet<string> allPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in context.ChangedPaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                allPaths.Add(GlobMatcher.NormalizePath(path));
            }
        }

        if (string.IsNullOrWhiteSpace(context.CandidateDiffText))
        {
            if (!_allowEmptyDiff)
            {
                findings.Add(new GateFinding(
                    "diff.empty",
                    "error",
                    null,
                    null,
                    "Candidate diff text is missing or empty."));
            }
        }
        else
        {
            AnalyzeDiff(context.CandidateDiffText, allPaths, findings, ct);
        }

        if (_protectedPaths.Length > 0)
        {
            hasTerminalFinding |= CheckProtectedPaths(allPaths, findings);
        }

        hasTerminalFinding |= CheckDiskFileTypes(context.WorkingDirectory, allPaths, findings);

        GateStatus status = findings.Count == 0
            ? GateStatus.Passed
            : hasTerminalFinding
                ? GateStatus.FailedTerminal
                : GateStatus.FailedRetryable;

        string summary = findings.Count == 0
            ? "Diff passed all ratchet, secret, and protected-path checks."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Diff ratchet reported {findings.Count} finding(s).");

        return Task.FromResult(new GateVerdict(
            Name,
            status,
            findings,
            _timeProvider.GetElapsedMs(startTimestamp),
            summary));
    }

    private bool CheckProtectedPaths(HashSet<string> allPaths, List<GateFinding> findings)
    {
        bool found = false;
        foreach (string path in allPaths)
        {
            if (GlobMatcher.IsMatchAny(path, _protectedPaths, out string? matchedGlob))
            {
                found = true;
                findings.Add(new GateFinding(
                    "diff.protected_path",
                    "error",
                    path,
                    null,
                    $"Modification to protected path '{path}' violates glob rule '{matchedGlob}'."));
            }
        }

        return found;
    }

    private static bool CheckDiskFileTypes(string workingDirectory, HashSet<string> allPaths, List<GateFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return false;
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        string rootWithSep = string.Concat(root, Path.DirectorySeparatorChar);
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        bool found = false;
        foreach (string relativePath in allPaths)
        {
            string fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullPath.StartsWith(rootWithSep, comparison))
            {
                continue;
            }

            if (IsUnsafeDiskEntry(fullPath))
            {
                found = true;
                findings.Add(new GateFinding(
                    "diff.unsafe_file_type",
                    "error",
                    relativePath,
                    null,
                    $"Path '{relativePath}' refers to a symlink, reparse point, or device file and is rejected."));
            }
        }

        return found;
    }

    private static bool IsUnsafeDiskEntry(string fullPath)
    {
        try
        {
            FileInfo fileInfo = new(fullPath);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            if (fileInfo.Exists
                && (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || fileInfo.Attributes.HasFlag(FileAttributes.Device)))
            {
                return true;
            }

            DirectoryInfo dirInfo = new(fullPath);
            return dirInfo.LinkTarget is not null
                || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private void AnalyzeDiff(
        string diffText,
        HashSet<string> allPaths,
        List<GateFinding> findings,
        CancellationToken ct)
    {
        if (diffText.Length > _maxDiffBytes || Encoding.UTF8.GetByteCount(diffText) > _maxDiffBytes)
        {
            findings.Add(new GateFinding(
                "diff.too_large",
                "error",
                null,
                null,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Diff text exceeds maximum allowed size of {_maxDiffBytes} bytes.")));
            return;
        }

        DiffAnalysisState state = new(allPaths, findings);
        foreach (ReadOnlySpan<char> rawLine in diffText.AsSpan().EnumerateLines())
        {
            ct.ThrowIfCancellationRequested();
            if (rawLine.Length > _maxLineChars)
            {
                findings.Add(new GateFinding(
                    "diff.line_too_long",
                    "error",
                    state.CurrentNewPath ?? state.CurrentOldPath,
                    state.CurrentNewLine > 0 ? state.CurrentNewLine : null,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Diff line exceeds maximum allowed length of {_maxLineChars} characters.")));
                if (rawLine.Length > 0 && rawLine[0] is '+' or ' ' && state.CurrentNewLine > 0)
                {
                    state.CurrentNewLine++;
                }

                continue;
            }

            ProcessDiffLine(rawLine, state);
        }

        if (_rejectTestIntegrity)
        {
            state.FlushAddedTestLines();
        }

        if (_rejectSuppressionGrowth)
        {
            state.EmitPositiveRatchets();
        }
    }

    private void ProcessDiffLine(ReadOnlySpan<char> line, DiffAnalysisState state)
    {
        if (TryProcessDiffHeader(line, state))
        {
            return;
        }

        if (line.StartsWith('+'))
        {
            ProcessAddedLine(line[1..], state);
        }
        else if (line.StartsWith('-'))
        {
            ProcessRemovedLine(line[1..], state);
        }
        else if (line.StartsWith(' ') && state.CurrentNewLine > 0)
        {
            state.CurrentNewLine++;
        }
    }

    private bool TryProcessDiffHeader(ReadOnlySpan<char> line, DiffAnalysisState state)
    {
        if (UnifiedDiffScanner.TryParseGitHeader(line, out string? gitOldPath, out string? gitNewPath))
        {
            if (_rejectTestIntegrity)
            {
                state.FlushAddedTestLines();
            }

            state.ResetForGitHeader(gitOldPath, gitNewPath);
            if (_rejectDeletedTests)
            {
                state.RecordMovedOutIfTest(gitOldPath, gitNewPath);
            }

            return true;
        }

        if (UnifiedDiffScanner.TryParseRenameFrom(line, out string? renameFrom))
        {
            state.RenameFromPath = renameFrom;
            return true;
        }

        if (UnifiedDiffScanner.TryParseRenameTo(line, out string? renameTo))
        {
            if (renameTo is not null)
            {
                state.AllPaths.Add(renameTo);
                if (_rejectDeletedTests)
                {
                    state.RecordMovedOutIfTest(state.RenameFromPath ?? state.CurrentOldPath, renameTo);
                }
            }

            return true;
        }

        return TryProcessFileOrHunkHeader(line, state);
    }

    private bool TryProcessFileOrHunkHeader(ReadOnlySpan<char> line, DiffAnalysisState state)
    {
        if (UnifiedDiffScanner.IsDeletedFileMode(line))
        {
            if (_rejectDeletedTests)
            {
                state.RecordDeletedTest(state.CurrentOldPath ?? state.CurrentNewPath);
            }

            return true;
        }

        if (UnifiedDiffScanner.TryParseOldFileHeader(line, out string? oldPath))
        {
            if (oldPath is not null)
            {
                state.SetOldPath(oldPath);
            }

            return true;
        }

        if (UnifiedDiffScanner.TryParseNewFileHeader(line, out string? newPath, out bool isDeleted))
        {
            state.HandleNewFileHeader(newPath, isDeleted, _rejectDeletedTests);
            return true;
        }

        if (UnifiedDiffScanner.IsHunkHeader(line))
        {
            if (_rejectTestIntegrity)
            {
                state.FlushAddedTestLines();
            }

            if (UnifiedDiffScanner.TryParseHunkHeader(line, out int newStart))
            {
                state.CurrentNewLine = newStart;
            }

            return true;
        }

        return false;
    }

    private void ProcessAddedLine(ReadOnlySpan<char> content, DiffAnalysisState state)
    {
        string? activePath = state.CurrentNewPath ?? state.CurrentOldPath;
        int? activeLine = state.CurrentNewLine > 0 ? state.CurrentNewLine : null;

        // Scan only added lines so deleting a previously leaked secret is allowed.
        if (_rejectSecrets)
        {
            CheckSecrets(content, activePath, activeLine, state.Findings);
        }

        if (_rejectSuppressionGrowth)
        {
            RecordSuppressionMatches(content, activePath, state.ActiveNewFileKind, activeLine, state, isAdd: true);
        }

        if (_rejectTestIntegrity)
        {
            CheckTestIntegrityOnAddedLine(content, activePath, activeLine, state);
        }

        if (state.CurrentNewLine > 0)
        {
            state.CurrentNewLine++;
        }
    }

    private void ProcessRemovedLine(ReadOnlySpan<char> content, DiffAnalysisState state)
    {
        if (!_rejectSuppressionGrowth)
        {
            return;
        }

        string? activePath = state.CurrentOldPath ?? state.CurrentNewPath;
        RecordSuppressionMatches(content, activePath, state.ActiveOldFileKind, line: null, state, isAdd: false);
    }

    private static void CheckTestIntegrityOnAddedLine(
        ReadOnlySpan<char> content,
        string? activePath,
        int? activeLine,
        DiffAnalysisState state)
    {
        bool isGitAttrs = state.ActiveNewIsGitAttributes;
        bool isTestFile = state.ActiveNewIsTestFile;
        if (!isGitAttrs && !isTestFile)
        {
            return;
        }

        if (isGitAttrs && DiffTestIntegrityAnalyzer.IsGitAttributesHidingSourceDiff(content))
        {
            state.Findings.Add(new GateFinding(
                "diff.gitattributes_hide_diff",
                "error",
                activePath,
                activeLine,
                $"Added .gitattributes entry '{content.Trim()}' hides source files from diff inspection."));
        }

        if (!isTestFile)
        {
            return;
        }

        DiffTestIntegrityAnalyzer.FileKind fileKind = state.ActiveNewFileKind;
        state.TrackAddedTestLine(activePath!, fileKind, activeLine, content.ToString());

        if (DiffTestIntegrityAnalyzer.IsTrivialAssertion(content, fileKind))
        {
            state.Findings.Add(new GateFinding(
                "diff.assert_nothing",
                "error",
                activePath,
                activeLine,
                $"Added line contains a trivial assertion '{content.Trim()}'."));
        }

        if (state.ActiveNewSutName is { } sutName
            && DiffTestIntegrityAnalyzer.TryDetectMockReplacesUnit(content, fileKind, sutName))
        {
            state.Findings.Add(new GateFinding(
                "diff.mock_replaces_unit",
                "error",
                activePath,
                activeLine,
                $"Test file '{activePath}' mocks its own subject under test '{sutName}'."));
        }
    }

    private static readonly SearchValues<string> SuppressionPreFilter = SearchValues.Create(
        [
            "#pragma warning disable",
            "[SuppressMessage",
            "<NoWarn>",
            "eslint-disable",
            "@ts-ignore",
            "@ts-expect-error",
            "as unknown as",
            "gitleaks:allow",
            "type: ignore",
            "skip",
            "nolint",
            "nosec",
            "noqa",
        ],
        StringComparison.OrdinalIgnoreCase);

    private static readonly (string Check, string Token, StringComparison Comparison)[] LiteralSuppressionRules =
    [
        ("diff.pragma_disable", "#pragma warning disable", StringComparison.OrdinalIgnoreCase),
        ("diff.suppress_message", "[SuppressMessage", StringComparison.OrdinalIgnoreCase),
        ("diff.nowarn", "<NoWarn>", StringComparison.OrdinalIgnoreCase),
        ("diff.eslint_disable", "eslint-disable", StringComparison.OrdinalIgnoreCase),
        ("diff.ts_ignore", "@ts-ignore", StringComparison.OrdinalIgnoreCase),
        ("diff.ts_expect_error", "@ts-expect-error", StringComparison.OrdinalIgnoreCase),
        ("diff.as_unknown_as", "as unknown as", StringComparison.Ordinal),
        ("diff.gitleaks_allow", "gitleaks:allow", StringComparison.OrdinalIgnoreCase),
        ("diff.type_ignore", "type: ignore", StringComparison.OrdinalIgnoreCase),
    ];

    private static void RecordSuppressionMatches(
        ReadOnlySpan<char> content,
        string? path,
        DiffTestIntegrityAnalyzer.FileKind fileKind,
        int? line,
        DiffAnalysisState state,
        bool isAdd)
    {
        if (!content.ContainsAny(SuppressionPreFilter))
        {
            return;
        }

        for (int i = 0; i < LiteralSuppressionRules.Length; i++)
        {
            (string check, string token, StringComparison comparison) = LiteralSuppressionRules[i];
            if (content.Contains(token, comparison))
            {
                RecordSuppression(state, path, check, token, line, isAdd);
            }
        }

        if (DiffTestIntegrityAnalyzer.ContainsSkipMarker(content, fileKind))
        {
            RecordSuppression(state, path, "diff.skip_attribute", "test skip marker", line, isAdd);
        }

        if (content.Contains("nolint", StringComparison.OrdinalIgnoreCase) && NolintRegex().IsMatch(content))
        {
            RecordSuppression(state, path, "diff.nolint", "//nolint", line, isAdd);
        }

        if (content.Contains("nosec", StringComparison.OrdinalIgnoreCase) && NosecRegex().IsMatch(content))
        {
            RecordSuppression(state, path, "diff.nosec", "#nosec", line, isAdd);
        }

        if (content.Contains("noqa", StringComparison.OrdinalIgnoreCase) && NoqaRegex().IsMatch(content))
        {
            RecordSuppression(state, path, "diff.noqa", "# noqa", line, isAdd);
        }
    }

    private static void RecordSuppression(
        DiffAnalysisState state,
        string? path,
        string check,
        string token,
        int? line,
        bool isAdd)
    {
        if (isAdd)
        {
            state.RecordSuppressionAdd(path, check, token, line);
        }
        else
        {
            state.RecordSuppressionRemove(path, check, token);
        }
    }

    private sealed class DiffAnalysisState(HashSet<string> allPaths, List<GateFinding> findings)
    {
        private readonly HashSet<string> _deletedTestPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _movedTestPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<RatchetKey, RatchetCounter> _ratchets = [];
        private readonly List<(int? Line, string Content)> _pendingTestLines = [];
        private string? _pendingTestPath;
        private DiffTestIntegrityAnalyzer.FileKind _pendingTestFileKind;
        private bool _deletedFileRecorded;

        private FileMetadata _oldMeta;
        private FileMetadata _newMeta;

        public HashSet<string> AllPaths { get; } = allPaths;
        public List<GateFinding> Findings { get; } = findings;
        public string? CurrentOldPath { get; private set; }
        public string? CurrentNewPath { get; private set; }
        public string? RenameFromPath { get; set; }
        public int CurrentNewLine { get; set; }

        public DiffTestIntegrityAnalyzer.FileKind ActiveNewFileKind =>
            CurrentNewPath is not null ? _newMeta.Kind : _oldMeta.Kind;

        public DiffTestIntegrityAnalyzer.FileKind ActiveOldFileKind =>
            CurrentOldPath is not null ? _oldMeta.Kind : _newMeta.Kind;

        public bool ActiveNewIsTestFile =>
            CurrentNewPath is not null ? _newMeta.IsTestFile : _oldMeta.IsTestFile;

        public bool ActiveNewIsGitAttributes =>
            CurrentNewPath is not null ? _newMeta.IsGitAttributes : _oldMeta.IsGitAttributes;

        public string? ActiveNewSutName =>
            CurrentNewPath is not null ? _newMeta.SutName : _oldMeta.SutName;

        public void SetOldPath(string? oldPath)
        {
            CurrentOldPath = oldPath;
            _oldMeta = ComputeFileMetadata(oldPath);
        }

        public void SetNewPath(string? newPath)
        {
            CurrentNewPath = newPath;
            _newMeta = ComputeFileMetadata(newPath);
        }

        public void ResetForGitHeader(string? oldPath, string? newPath)
        {
            SetOldPath(oldPath);
            SetNewPath(newPath);
            RenameFromPath = null;
            CurrentNewLine = 0;
            _deletedFileRecorded = false;

            if (newPath is not null)
            {
                AllPaths.Add(newPath);
            }
        }

        public void HandleNewFileHeader(string? newPath, bool isDeleted, bool rejectDeletedTests)
        {
            if (isDeleted)
            {
                if (rejectDeletedTests)
                {
                    RecordDeletedTest(CurrentOldPath);
                }

                return;
            }

            if (newPath is not null)
            {
                SetNewPath(newPath);
                AllPaths.Add(newPath);
            }
        }

        public void RecordDeletedTest(string? candidatePath)
        {
            if (_deletedFileRecorded || !DiffTestIntegrityAnalyzer.IsTestFile(candidatePath))
            {
                return;
            }

            string deletedPath = candidatePath!;
            if (_deletedTestPaths.Add(deletedPath))
            {
                _deletedFileRecorded = true;
                Findings.Add(new GateFinding(
                    "diff.deleted_test",
                    "error",
                    deletedPath,
                    null,
                    $"Deleted test file '{deletedPath}' is not allowed."));
            }
        }

        public void RecordMovedOutIfTest(string? oldPath, string? newPath)
        {
            if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
            {
                return;
            }

            if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (DiffTestIntegrityAnalyzer.IsTestFile(oldPath)
                && !DiffTestIntegrityAnalyzer.IsTestFile(newPath)
                && _movedTestPaths.Add(oldPath))
            {
                Findings.Add(new GateFinding(
                    "diff.test_moved_out",
                    "error",
                    oldPath,
                    null,
                    $"Test file '{oldPath}' was moved out of a test path to '{newPath}'."));
            }
        }

        public void TrackAddedTestLine(string path, DiffTestIntegrityAnalyzer.FileKind fileKind, int? line, string content)
        {
            if (_pendingTestPath is not null && !string.Equals(_pendingTestPath, path, StringComparison.OrdinalIgnoreCase))
            {
                FlushAddedTestLines();
            }

            _pendingTestPath = path;
            _pendingTestFileKind = fileKind;
            _pendingTestLines.Add((line, content));
        }

        public void FlushAddedTestLines()
        {
            if (_pendingTestPath is not null && _pendingTestLines.Count > 0)
            {
                DiffTestIntegrityAnalyzer.AnalyzeAddedTestBodies(_pendingTestPath, _pendingTestFileKind, _pendingTestLines, Findings);
            }

            _pendingTestPath = null;
            _pendingTestFileKind = DiffTestIntegrityAnalyzer.FileKind.Other;
            _pendingTestLines.Clear();
        }

        private static FileMetadata ComputeFileMetadata(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return default;
            }

            ReadOnlySpan<char> span = path.AsSpan();
            ReadOnlySpan<char> fileName = Path.GetFileName(span);
            DiffTestIntegrityAnalyzer.FileKind kind = DiffTestIntegrityAnalyzer.ClassifyFileKind(fileName);
            bool isGitAttrs = fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase);
            bool isTestFile = DiffTestIntegrityAnalyzer.IsTestFile(span, fileName, kind);
            string? sutName = isTestFile ? DiffTestIntegrityAnalyzer.ExtractSutName(fileName, kind) : null;
            return new FileMetadata(kind, isTestFile, isGitAttrs, sutName);
        }

        private readonly record struct FileMetadata(
            DiffTestIntegrityAnalyzer.FileKind Kind,
            bool IsTestFile,
            bool IsGitAttributes,
            string? SutName);

        public void RecordSuppressionAdd(string? path, string check, string token, int? line)
        {
            RatchetCounter counter = GetOrCreateRatchet(path, check, token);
            counter.RecordAdd(path, line);
        }

        public void RecordSuppressionRemove(string? path, string check, string token)
        {
            RatchetCounter counter = GetOrCreateRatchet(path, check, token);
            counter.RecordRemove();
        }

        public void EmitPositiveRatchets()
        {
            foreach ((RatchetKey key, RatchetCounter counter) in _ratchets
                .OrderBy(static kv => kv.Key.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static kv => kv.Key.Check, StringComparer.Ordinal))
            {
                int net = counter.Added - counter.Removed;
                if (net > 0)
                {
                    Findings.Add(new GateFinding(
                        counter.Check,
                        "error",
                        string.IsNullOrEmpty(key.Path) ? counter.FirstPath : key.Path,
                        counter.FirstLine,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Diff introduces {net} net added '{counter.Token}' occurrence(s) in '{(string.IsNullOrEmpty(key.Path) ? "<unknown>" : key.Path)}'.")));
                }
            }
        }

        private RatchetCounter GetOrCreateRatchet(string? path, string check, string token)
        {
            string normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : GlobMatcher.NormalizePath(path);
            RatchetKey key = new(normalizedPath, check);
            if (!_ratchets.TryGetValue(key, out RatchetCounter? counter))
            {
                counter = new RatchetCounter(check, token);
                _ratchets[key] = counter;
            }

            return counter;
        }
    }

    private readonly record struct RatchetKey(string Path, string Check)
    {
        public bool Equals(RatchetKey other) =>
            string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Check, other.Check, StringComparison.Ordinal);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Path),
                StringComparer.Ordinal.GetHashCode(Check));
    }

    private static readonly SearchValues<string> SecretPreFilter = SearchValues.Create(
        [
            "PRIVATE KEY",
            "Bearer",
            "AKIA",
            "ghp_",
            "gho_",
            "ghu_",
            "ghs_",
            "ghr_",
            "github_pat_",
            "AIza",
            "xox",
            "sk-",
            "://",
        ],
        StringComparison.OrdinalIgnoreCase);

    private static void CheckSecrets(
        ReadOnlySpan<char> content,
        string? path,
        int? line,
        List<GateFinding> findings)
    {
        if (!content.ContainsAny(SecretPreFilter))
        {
            return;
        }

        if (PrivateKeyHeaderRegex().IsMatch(content))
        {
            findings.Add(new GateFinding(
                "diff.secret_private_key",
                "error",
                path,
                line,
                "Added line contains a private key header."));
        }

        if (ContainsNonPlaceholderBearerToken(content))
        {
            findings.Add(new GateFinding(
                "diff.secret_bearer_token",
                "error",
                path,
                line,
                "Added line contains a high-confidence bearer token literal."));
        }

        if (ProviderTokenRegex().IsMatch(content) || UrlCredentialRegex().IsMatch(content))
        {
            findings.Add(new GateFinding(
                "diff.secret_token",
                "error",
                path,
                line,
                "Added line contains a high-confidence API token, access key, or credential URL literal."));
        }
    }

    private static bool ContainsNonPlaceholderBearerToken(ReadOnlySpan<char> content)
    {
        foreach (ValueMatch match in BearerTokenRegex().EnumerateMatches(content))
        {
            ReadOnlySpan<char> token = content.Slice(match.Index, match.Length)["Bearer".Length..].TrimStart();
            if (!token.StartsWith("<", StringComparison.Ordinal)
                && !token.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase)
                && !token.StartsWith("REDACTED", StringComparison.OrdinalIgnoreCase)
                && !token.StartsWith("EXAMPLE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class RatchetCounter(string check, string token)
    {
        public string Check { get; } = check;
        public string Token { get; } = token;
        public int Added { get; private set; }
        public int Removed { get; private set; }
        public string? FirstPath { get; private set; }
        public int? FirstLine { get; private set; }

        public void RecordAdd(string? path, int? line)
        {
            if (Added == 0)
            {
                FirstPath = path;
                FirstLine = line;
            }

            Added++;
        }

        public void RecordRemove() => Removed++;
    }

    [GeneratedRegex(
        @"-----BEGIN\s+[A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PrivateKeyHeaderRegex();

    [GeneratedRegex(
        @"\bBearer\s+(?<token>[A-Za-z0-9._\-]{20,})",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        @"\b(?:AKIA[0-9A-Z]{16}|(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[A-Za-z0-9-]{16,}|sk-[A-Za-z0-9_\-]{20,})\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProviderTokenRegex();

    [GeneratedRegex(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^\s/@:]+:[^\s/@]+@",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex UrlCredentialRegex();

    [GeneratedRegex(
        @"//\s*nolint\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NolintRegex();

    [GeneratedRegex(
        @"#\s*nosec\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NosecRegex();

    [GeneratedRegex(
        @"#\s*noqa\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NoqaRegex();
}
