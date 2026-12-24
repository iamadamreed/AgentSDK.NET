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
    private readonly TimeProvider _timeProvider;
    private readonly int _maxDiffBytes;
    private readonly int _maxLineChars;

    /// <summary>
    /// Initializes a new instance of the <see cref="DiffRatchetStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this gate.</param>
    /// <param name="protectedPaths">Glob patterns identifying protected paths that must not be modified.</param>
    /// <param name="rejectSuppressionGrowth">Whether to reject net added warning suppressions or skipped tests.</param>
    /// <param name="rejectDeletedTests">Whether to reject deleted files matching <c>*Tests.cs</c>.</param>
    /// <param name="rejectSecrets">Whether to reject high-confidence secret literals on added lines.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    /// <param name="maxDiffBytes">Maximum diff payload size in UTF-8 bytes. Defaults to 16 MiB.</param>
    /// <param name="maxLineChars">Maximum line length in characters before failing closed. Defaults to 64 Ki characters.</param>
    public DiffRatchetStageGate(
        string name = "diff-ratchet",
        IReadOnlyList<string>? protectedPaths = null,
        bool rejectSuppressionGrowth = true,
        bool rejectDeletedTests = true,
        bool rejectSecrets = true,
        TimeProvider? timeProvider = null,
        int maxDiffBytes = DefaultMaxDiffBytes,
        int maxLineChars = DefaultMaxLineChars)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDiffBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineChars);

        Name = name;
        _protectedPaths = protectedPaths is null ? [] : [.. protectedPaths];
        _rejectSuppressionGrowth = rejectSuppressionGrowth;
        _rejectDeletedTests = rejectDeletedTests;
        _rejectSecrets = rejectSecrets;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxDiffBytes = maxDiffBytes;
        _maxLineChars = maxLineChars;
    }

    /// <inheritdoc />
    public string Name { get; }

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

        if (!string.IsNullOrEmpty(context.CandidateDiffText))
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
            GetElapsedMs(startTimestamp),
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

        if (_rejectSuppressionGrowth)
        {
            EmitIfNetPositive(state.PragmaDisable, findings);
            EmitIfNetPositive(state.SuppressMessage, findings);
            EmitIfNetPositive(state.SkipAttribute, findings);
        }
    }

    private void ProcessDiffLine(ReadOnlySpan<char> line, DiffAnalysisState state)
    {
        if (line.StartsWith("diff --git ", StringComparison.Ordinal))
        {
            state.HandleGitHeader(line);
            return;
        }

        if (line.StartsWith("deleted file mode ", StringComparison.Ordinal))
        {
            if (_rejectDeletedTests)
            {
                state.RecordDeletedTest(state.CurrentOldPath ?? state.CurrentNewPath);
            }

            return;
        }

        if (line.StartsWith("--- ", StringComparison.Ordinal))
        {
            state.HandleOldFileHeader(line[4..].Trim());
            return;
        }

        if (line.StartsWith("+++ ", StringComparison.Ordinal))
        {
            state.HandleNewFileHeader(line[4..].Trim(), _rejectDeletedTests);
            return;
        }

        if (line.StartsWith("@@ ", StringComparison.Ordinal))
        {
            state.HandleHunkHeader(line.ToString());
            return;
        }

        if (line.StartsWith('+'))
        {
            ProcessAddedLine(line[1..].ToString(), state);
        }
        else if (line.StartsWith('-'))
        {
            ProcessRemovedLine(line[1..].ToString(), state);
        }
        else if (line.StartsWith(' ') && state.CurrentNewLine > 0)
        {
            state.CurrentNewLine++;
        }
    }

    private void ProcessAddedLine(string content, DiffAnalysisState state)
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
            if (content.Contains("#pragma warning disable", StringComparison.OrdinalIgnoreCase))
            {
                state.PragmaDisable.RecordAdd(activePath, activeLine);
            }

            if (content.Contains("[SuppressMessage", StringComparison.OrdinalIgnoreCase))
            {
                state.SuppressMessage.RecordAdd(activePath, activeLine);
            }

            if (ContainsSkipMarker(content))
            {
                state.SkipAttribute.RecordAdd(activePath, activeLine);
            }
        }

        if (state.CurrentNewLine > 0)
        {
            state.CurrentNewLine++;
        }
    }

    private void ProcessRemovedLine(string content, DiffAnalysisState state)
    {
        if (!_rejectSuppressionGrowth)
        {
            return;
        }

        if (content.Contains("#pragma warning disable", StringComparison.OrdinalIgnoreCase))
        {
            state.PragmaDisable.RecordRemove();
        }

        if (content.Contains("[SuppressMessage", StringComparison.OrdinalIgnoreCase))
        {
            state.SuppressMessage.RecordRemove();
        }

        if (ContainsSkipMarker(content))
        {
            state.SkipAttribute.RecordRemove();
        }
    }

    private sealed class DiffAnalysisState(HashSet<string> allPaths, List<GateFinding> findings)
    {
        private readonly HashSet<string> _deletedTestPaths = new(StringComparer.OrdinalIgnoreCase);
        private bool _deletedFileRecorded;

        public HashSet<string> AllPaths { get; } = allPaths;
        public List<GateFinding> Findings { get; } = findings;
        public string? CurrentOldPath { get; private set; }
        public string? CurrentNewPath { get; private set; }
        public int CurrentNewLine { get; set; }
        public RatchetCounter PragmaDisable { get; } = new("diff.pragma_disable", "#pragma warning disable");
        public RatchetCounter SuppressMessage { get; } = new("diff.suppress_message", "[SuppressMessage");
        public RatchetCounter SkipAttribute { get; } = new("diff.skip_attribute", "[Skip]");

        public void HandleGitHeader(ReadOnlySpan<char> line)
        {
            CurrentOldPath = null;
            CurrentNewPath = null;
            CurrentNewLine = 0;
            _deletedFileRecorded = false;

            ReadOnlySpan<char> rest = line["diff --git ".Length..].TrimStart();
            if (TryReadGitPath(rest, out string oldRaw, out int oldConsumed))
            {
                ReadOnlySpan<char> second = rest[oldConsumed..].TrimStart();
                if (TryReadGitPath(second, out string newRaw, out _))
                {
                    CurrentOldPath = StripDiffPrefix(oldRaw, "a/");
                    CurrentNewPath = StripDiffPrefix(newRaw, "b/");
                    AllPaths.Add(CurrentNewPath);
                }
            }
        }

        public void HandleOldFileHeader(ReadOnlySpan<char> rawSpan)
        {
            string rawPath = UnquoteIfQuoted(rawSpan);
            if (!string.Equals(rawPath, "/dev/null", StringComparison.Ordinal))
            {
                CurrentOldPath = StripDiffPrefix(rawPath, "a/");
            }
        }

        public void HandleNewFileHeader(ReadOnlySpan<char> rawSpan, bool rejectDeletedTests)
        {
            string rawPath = UnquoteIfQuoted(rawSpan);
            if (string.Equals(rawPath, "/dev/null", StringComparison.Ordinal))
            {
                if (rejectDeletedTests)
                {
                    RecordDeletedTest(CurrentOldPath);
                }

                return;
            }

            CurrentNewPath = StripDiffPrefix(rawPath, "b/");
            AllPaths.Add(CurrentNewPath);
        }

        public void HandleHunkHeader(string line)
        {
            Match hunkMatch = HunkHeaderRegex().Match(line);
            if (hunkMatch.Success && int.TryParse(
                    hunkMatch.Groups["newStart"].Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int newStart))
            {
                CurrentNewLine = newStart;
            }
        }

        public void RecordDeletedTest(string? candidatePath)
        {
            if (_deletedFileRecorded || !IsTestFile(candidatePath))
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
    }

    private static bool TryReadGitPath(ReadOnlySpan<char> input, out string path, out int consumed)
    {
        if (input.IsEmpty)
        {
            path = string.Empty;
            consumed = 0;
            return false;
        }

        if (input[0] == '"')
        {
            StringBuilder sb = new();
            for (int i = 1; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '\\' && i + 1 < input.Length)
                {
                    sb.Append(UnescapeGitChar(input, ref i));
                    continue;
                }

                if (c == '"')
                {
                    path = sb.ToString();
                    consumed = i + 1;
                    return true;
                }

                sb.Append(c);
            }

            path = string.Empty;
            consumed = 0;
            return false;
        }

        int spaceIndex = input.IndexOf(' ');
        if (spaceIndex < 0)
        {
            path = input.ToString();
            consumed = input.Length;
        }
        else
        {
            path = input[..spaceIndex].ToString();
            consumed = spaceIndex;
        }

        return path.Length > 0;
    }

    private static string UnquoteIfQuoted(ReadOnlySpan<char> raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && TryReadGitPath(raw, out string unquoted, out _))
        {
            return unquoted;
        }

        return raw.ToString();
    }

    private static char UnescapeGitChar(ReadOnlySpan<char> input, ref int index)
    {
        char next = input[++index];
        return next switch
        {
            't' => '\t',
            'n' => '\n',
            'r' => '\r',
            'b' => '\b',
            'f' => '\f',
            '"' => '"',
            '\\' => '\\',
            _ => next,
        };
    }

    private static void CheckSecrets(
        string content,
        string? path,
        int? line,
        List<GateFinding> findings)
    {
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

    private static bool ContainsNonPlaceholderBearerToken(string content)
    {
        foreach (Match match in BearerTokenRegex().Matches(content))
        {
            ReadOnlySpan<char> token = match.Groups["token"].ValueSpan;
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

    private static void EmitIfNetPositive(RatchetCounter counter, List<GateFinding> findings)
    {
        int net = counter.Added - counter.Removed;
        if (net > 0)
        {
            findings.Add(new GateFinding(
                counter.Check,
                "error",
                counter.FirstPath,
                counter.FirstLine,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Diff introduces {net} net added '{counter.Token}' occurrence(s).")));
        }
    }

    private static bool ContainsSkipMarker(string content)
    {
        return content.Contains("[Skip]", StringComparison.OrdinalIgnoreCase)
            || TestSkipAttributeRegex().IsMatch(content);
    }

    private static bool IsTestFile(string? path)
    {
        return !string.IsNullOrEmpty(path)
            && path.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripDiffPrefix(string path, string prefix)
    {
        string normalized = GlobMatcher.NormalizePath(path);
        return normalized.StartsWith(prefix, StringComparison.Ordinal)
            ? normalized[prefix.Length..]
            : normalized;
    }

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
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
        @"^@@ -\d+(?:,\d+)? \+(?<newStart>\d+)(?:,\d+)? @@",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex HunkHeaderRegex();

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
        @"\[(?:Fact|Theory|Test|TestMethod)\s*\([^]]*\bSkip\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TestSkipAttributeRegex();
}
