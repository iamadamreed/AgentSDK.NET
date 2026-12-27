using System.Buffers;
using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace AgentSdk.StageGates;

/// <summary>
/// Language-aware test-integrity and <c>.gitattributes</c> diff-hiding analyzer for
/// <see cref="DiffRatchetStageGate"/>.
/// </summary>
internal static partial class DiffTestIntegrityAnalyzer
{
    public enum FileKind
    {
        Other = 0,
        CSharp,
        Go,
        Python,
        JsTs,
    }

    private static readonly FrozenSet<string> BinaryAssetExtensions = new[]
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".tiff",
        ".pdf", ".zip", ".gz", ".bz2", ".xz", ".tar", ".7z",
        ".dll", ".exe", ".so", ".dylib", ".pdb", ".bin", ".pb",
        ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".mp3", ".mp4", ".wav", ".mov", ".avi", ".ogg",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> BinaryAssetExtensionsLookup =
        BinaryAssetExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<char> WhitespaceSeparators = SearchValues.Create([' ', '\t']);

    private static readonly string[] CSharpTestSuffixes = ["Tests", "Test", "Spec"];
    private static readonly string[] JsTestMarkers = [".test", ".spec"];
    private static readonly string[] CSharpMockPrefixes = ["new Mock<", "Substitute.For<", "A.Fake<", "Mock.Of<"];

    private static readonly SearchValues<string> SkipPreFilter = SearchValues.Create(
        ["skip"],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> TrivialAssertPreFilter = SearchValues.Create(
        ["Assert.", "expect", "assert"],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> CSharpMockPreFilter = SearchValues.Create(
        CSharpMockPrefixes,
        StringComparison.Ordinal);

    public static FileKind ClassifyFileKind(ReadOnlySpan<char> path)
    {
        if (path.IsWhiteSpace())
        {
            return FileKind.Other;
        }

        ReadOnlySpan<char> ext = Path.GetExtension(path);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return FileKind.CSharp;
        }

        if (ext.Equals(".go", StringComparison.OrdinalIgnoreCase))
        {
            return FileKind.Go;
        }

        if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            return FileKind.Python;
        }

        return IsJsTsExtension(ext) ? FileKind.JsTs : FileKind.Other;
    }

    public static bool IsTestFile(string? path) =>
        path is not null && IsTestFile(path.AsSpan());

    public static bool IsTestFile(ReadOnlySpan<char> path)
    {
        if (path.IsWhiteSpace())
        {
            return false;
        }

        ReadOnlySpan<char> fileName = Path.GetFileName(path);
        FileKind kind = ClassifyFileKind(fileName);
        return IsTestFile(path, fileName, kind);
    }

    public static bool IsTestFile(ReadOnlySpan<char> path, ReadOnlySpan<char> fileName, FileKind kind) => kind switch
    {
        FileKind.CSharp =>
            fileName.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith("Test.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith("Spec.cs", StringComparison.OrdinalIgnoreCase),
        FileKind.Go => fileName.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase),
        FileKind.Python =>
            fileName.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase),
        FileKind.JsTs =>
            fileName.Contains(".test.", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".spec.", StringComparison.OrdinalIgnoreCase)
            || ContainsTestsDirectorySegment(path),
        _ => false,
    };

    public static bool IsGitAttributesFile(string? path) =>
        path is not null && IsGitAttributesFile(path.AsSpan());

    public static bool IsGitAttributesFile(ReadOnlySpan<char> path)
    {
        if (path.IsWhiteSpace())
        {
            return false;
        }

        return Path.GetFileName(path).Equals(".gitattributes", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ContainsSkipMarker(ReadOnlySpan<char> content, ReadOnlySpan<char> path) =>
        ContainsSkipMarker(content, ClassifyFileKind(path));

    public static bool ContainsSkipMarker(ReadOnlySpan<char> content, FileKind kind)
    {
        if (!content.ContainsAny(SkipPreFilter))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = content.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
        {
            return false;
        }

        return kind switch
        {
            FileKind.Go => GoSkipRegex().IsMatch(content),
            FileKind.Python => PythonSkipRegex().IsMatch(content),
            FileKind.JsTs => JsSkipRegex().IsMatch(content),
            FileKind.CSharp => CSharpSkipRegex().IsMatch(content),
            _ => CSharpSkipRegex().IsMatch(content)
                || JsSkipRegex().IsMatch(content)
                || PythonSkipRegex().IsMatch(content),
        };
    }

    public static bool IsTrivialAssertion(ReadOnlySpan<char> content, ReadOnlySpan<char> path) =>
        IsTrivialAssertion(content, ClassifyFileKind(path));

    public static bool IsTrivialAssertion(ReadOnlySpan<char> content, FileKind kind)
    {
        if (!content.ContainsAny(TrivialAssertPreFilter))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = content.Trim();
        if (trimmed.IsEmpty || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#'))
        {
            return false;
        }

        return kind switch
        {
            FileKind.Python => PythonTrivialAssertRegex().IsMatch(trimmed),
            FileKind.JsTs => JsTrivialAssertRegex().IsMatch(trimmed),
            FileKind.CSharp => CSharpTrivialAssertRegex().IsMatch(trimmed),
            _ => CSharpTrivialAssertRegex().IsMatch(trimmed)
                || JsTrivialAssertRegex().IsMatch(trimmed)
                || PythonTrivialAssertRegex().IsMatch(trimmed),
        };
    }

    public static bool TryDetectMockReplacesUnit(
        ReadOnlySpan<char> content,
        FileKind kind,
        ReadOnlySpan<char> sutName)
    {
        if (sutName.Length < 3)
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = content.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#'))
        {
            return false;
        }

        return kind switch
        {
            FileKind.CSharp => IsCSharpMockOfSut(content, sutName),
            FileKind.JsTs => IsJsMockOfSut(content, sutName),
            FileKind.Python => IsPythonMockOfSut(content, sutName),
            _ => false,
        };
    }

    public static bool IsGitAttributesHidingSourceDiff(ReadOnlySpan<char> content)
    {
        ReadOnlySpan<char> trimmed = content.Trim();
        if (trimmed.IsEmpty || trimmed.StartsWith('#'))
        {
            return false;
        }

        if (!trimmed.Contains("-diff", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("binary", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int tokenIndex = 0;
        foreach (Range range in trimmed.SplitAny(WhitespaceSeparators))
        {
            ReadOnlySpan<char> token = trimmed[range];
            if (token.IsEmpty)
            {
                continue;
            }

            if (tokenIndex == 0)
            {
                if (IsBinaryAssetPattern(token))
                {
                    return false;
                }
            }
            else if (token.Equals("-diff", StringComparison.OrdinalIgnoreCase)
                || token.Equals("binary", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            tokenIndex++;
        }

        return false;
    }

    public static string? ExtractSutName(ReadOnlySpan<char> path, FileKind kind)
    {
        ReadOnlySpan<char> fileName = Path.GetFileName(path);
        ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(fileName);

        if (kind == FileKind.CSharp)
        {
            foreach (string suffix in CSharpTestSuffixes)
            {
                if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
                {
                    return stem[..^suffix.Length].ToString();
                }
            }
        }
        else if (kind == FileKind.Go && stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase))
        {
            return stem[..^"_test".Length].ToString();
        }
        else if (kind == FileKind.Python)
        {
            if (stem.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
            {
                return stem["test_".Length..].ToString();
            }

            if (stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase))
            {
                return stem[..^"_test".Length].ToString();
            }
        }
        else if (kind == FileKind.JsTs)
        {
            foreach (string marker in JsTestMarkers)
            {
                int idx = stem.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    return stem[..idx].ToString();
                }
            }
        }

        return null;
    }

    public static void AnalyzeAddedTestBodies(
        string path,
        FileKind kind,
        IReadOnlyList<(int? Line, string Content)> addedLines,
        List<GateFinding> findings)
    {
        if (addedLines.Count == 0)
        {
            return;
        }

        switch (kind)
        {
            case FileKind.CSharp:
                CheckCSharpZeroAssertionBodies(path, addedLines, findings);
                break;
            case FileKind.JsTs:
                CheckBraceTestBodies(path, addedLines, JsTestStartRegex(), JsAssertionRegex(), findings);
                break;
            case FileKind.Go:
                CheckBraceTestBodies(path, addedLines, GoTestStartRegex(), GoAssertionRegex(), findings);
                break;
            case FileKind.Python:
                CheckPythonZeroAssertionBodies(path, addedLines, findings);
                break;
        }
    }

    private static bool ContainsTestsDirectorySegment(ReadOnlySpan<char> path)
    {
        if (path.StartsWith("__tests__/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("__tests__\\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.Contains("/__tests__/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\__tests__\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/__tests__\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\__tests__/", StringComparison.OrdinalIgnoreCase);
    }

    private static void CheckCSharpZeroAssertionBodies(
        string path,
        IReadOnlyList<(int? Line, string Content)> addedLines,
        List<GateFinding> findings)
    {
        bool sawTestAttr = false;
        int i = 0;
        while (i < addedLines.Count)
        {
            string line = addedLines[i].Content;
            if (CSharpTestAttributeRegex().IsMatch(line))
            {
                sawTestAttr = true;
                i++;
                continue;
            }

            if (sawTestAttr && CSharpMethodDeclRegex().IsMatch(line))
            {
                int? startLine = addedLines[i].Line;
                sawTestAttr = false;
                if (TryScanBraceBody(addedLines, i, out int endIndex, out string body))
                {
                    if (!CSharpAssertionRegex().IsMatch(body))
                    {
                        findings.Add(new GateFinding(
                            "diff.assert_nothing",
                            "error",
                            path,
                            startLine,
                            "Newly added test method contains no assertion calls."));
                    }

                    i = endIndex + 1;
                    continue;
                }
            }
            else if (sawTestAttr && !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('['))
            {
                sawTestAttr = false;
            }

            i++;
        }
    }

    private static void CheckBraceTestBodies(
        string path,
        IReadOnlyList<(int? Line, string Content)> addedLines,
        Regex startRegex,
        Regex assertionRegex,
        List<GateFinding> findings)
    {
        int i = 0;
        while (i < addedLines.Count)
        {
            if (startRegex.IsMatch(addedLines[i].Content)
                && TryScanBraceBody(addedLines, i, out int endIndex, out string body))
            {
                if (!assertionRegex.IsMatch(body))
                {
                    findings.Add(new GateFinding(
                        "diff.assert_nothing",
                        "error",
                        path,
                        addedLines[i].Line,
                        "Newly added test body contains no assertion calls."));
                }

                i = endIndex + 1;
                continue;
            }

            i++;
        }
    }

    private static void CheckPythonZeroAssertionBodies(
        string path,
        IReadOnlyList<(int? Line, string Content)> addedLines,
        List<GateFinding> findings)
    {
        int i = 0;
        while (i < addedLines.Count)
        {
            string line = addedLines[i].Content;
            if (!PythonTestStartRegex().IsMatch(line))
            {
                i++;
                continue;
            }

            int defIndent = CountLeadingSpaces(line);
            int? startLine = addedLines[i].Line;
            List<string> bodyLines = [];
            int j = i + 1;
            while (j < addedLines.Count)
            {
                string next = addedLines[j].Content;
                if (!string.IsNullOrWhiteSpace(next) && CountLeadingSpaces(next) <= defIndent)
                {
                    break;
                }

                bodyLines.Add(next);
                j++;
            }

            string body = string.Join('\n', bodyLines);
            if (bodyLines.Count > 0 && !PythonAssertionRegex().IsMatch(body))
            {
                findings.Add(new GateFinding(
                    "diff.assert_nothing",
                    "error",
                    path,
                    startLine,
                    "Newly added Python test function contains no assertion calls."));
            }

            i = j;
        }
    }

    private static bool TryScanBraceBody(
        IReadOnlyList<(int? Line, string Content)> addedLines,
        int startIndex,
        out int endIndex,
        out string body)
    {
        endIndex = startIndex;
        body = string.Empty;
        int depth = 0;
        bool opened = false;
        List<string> captured = [];

        for (int i = startIndex; i < addedLines.Count; i++)
        {
            string line = addedLines[i].Content;
            captured.Add(line);
            foreach (char c in line)
            {
                if (c == '{')
                {
                    depth++;
                    opened = true;
                }
                else if (c == '}' && opened)
                {
                    depth--;
                    if (depth == 0)
                    {
                        endIndex = i;
                        body = string.Join('\n', captured);
                        return true;
                    }
                }
            }

            if (!opened && i > startIndex + 3)
            {
                break;
            }
        }

        return false;
    }

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        while (count < line.Length && (line[count] == ' ' || line[count] == '\t'))
        {
            count++;
        }

        return count;
    }

    private static bool IsCSharpMockOfSut(ReadOnlySpan<char> content, ReadOnlySpan<char> sutName)
    {
        if (!content.ContainsAny(CSharpMockPreFilter))
        {
            return false;
        }

        foreach (string prefix in CSharpMockPrefixes)
        {
            ReadOnlySpan<char> remaining = content;
            int idx;
            while ((idx = remaining.IndexOf(prefix, StringComparison.Ordinal)) >= 0)
            {
                remaining = remaining[(idx + prefix.Length)..];
                ReadOnlySpan<char> after = remaining.TrimStart();
                if (after.StartsWith(sutName, StringComparison.Ordinal)
                    && after.Length > sutName.Length
                    && after[sutName.Length] is '>' or ',' or ' ')
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsJsMockOfSut(ReadOnlySpan<char> content, ReadOnlySpan<char> sutName)
    {
        if (!content.Contains(".mock", StringComparison.Ordinal))
        {
            return false;
        }

        string text = content.ToString();
        foreach (Match match in JsMockCallRegex().Matches(text))
        {
            ReadOnlySpan<char> target = match.Groups["target"].ValueSpan;
            int lastSlash = Math.Max(target.LastIndexOf('/'), target.LastIndexOf('\\'));
            ReadOnlySpan<char> fileName = lastSlash >= 0 ? target[(lastSlash + 1)..] : target;
            ReadOnlySpan<char> leaf = Path.GetFileNameWithoutExtension(fileName);
            if (leaf.Equals(sutName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPythonMockOfSut(ReadOnlySpan<char> content, ReadOnlySpan<char> sutName)
    {
        if (!content.Contains("patch", StringComparison.Ordinal))
        {
            return false;
        }

        string text = content.ToString();
        foreach (Match match in PythonPatchRegex().Matches(text))
        {
            ReadOnlySpan<char> target = match.Groups["target"].ValueSpan;
            int lastDot = target.LastIndexOf('.');
            ReadOnlySpan<char> leaf = lastDot >= 0 ? target[(lastDot + 1)..] : target;
            if (leaf.Equals(sutName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBinaryAssetPattern(ReadOnlySpan<char> pattern)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(pattern);
        return !ext.IsEmpty && BinaryAssetExtensionsLookup.Contains(ext);
    }

    private static bool IsJsTsExtension(ReadOnlySpan<char> ext) =>
        ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".jsx", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".tsx", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".cjs", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(
        @"\[Skip\]|\[(?:Fact|Theory|Test|TestMethod)\s*\([^]]*\bSkip\s*=|\bSkip\.Test\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CSharpSkipRegex();

    [GeneratedRegex(
        @"\b(?:it|test|describe)\.skip\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsSkipRegex();

    [GeneratedRegex(
        @"\bt\.Skip(?:f|Now)?\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GoSkipRegex();

    [GeneratedRegex(
        @"@(?:pytest\.mark\.skip|unittest\.skip)\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PythonSkipRegex();

    [GeneratedRegex(
        @"Assert\.True\s*\(\s*true\s*\)|Assert\.False\s*\(\s*false\s*\)|Assert\.That\s*\(\s*true\s*\)\s*\.\s*IsTrue\s*\(\s*\)|Assert\.That\s*\(\s*false\s*\)\s*\.\s*IsFalse\s*\(\s*\)|Assert\.That\s*\(\s*true\s*\)\s*\.\s*IsEqualTo\s*\(\s*true\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CSharpTrivialAssertRegex();

    [GeneratedRegex(
        @"expect\s*\(\s*true\s*\)\s*\.\s*toBe\s*\(\s*true\s*\)|expect\s*\(\s*true\s*\)\s*\.\s*toBeTruthy\s*\(\s*\)|expect\s*\(\s*1\s*\)\s*\.\s*toBe\s*\(\s*1\s*\)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsTrivialAssertRegex();

    [GeneratedRegex(
        @"^(?:assert\s+True\s*(?:#.*)?|self\.assertTrue\s*\(\s*True\s*\)\s*)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PythonTrivialAssertRegex();

    [GeneratedRegex(
        @"^\s*\[(?:Fact|Theory|Test|TestMethod)\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CSharpTestAttributeRegex();

    [GeneratedRegex(
        @"\b(?:public|internal|private|protected)\s+(?:static\s+)?(?:async\s+)?(?:void|Task(?:<[^>]+>)?|ValueTask(?:<[^>]+>)?)\s+[A-Za-z_][A-Za-z0-9_]*\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CSharpMethodDeclRegex();

    [GeneratedRegex(
        @"\bAssert\.|\.Should\b|\.Verify\s*\(|\bThrows\w*\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CSharpAssertionRegex();

    [GeneratedRegex(
        @"^\s*(?:it|test)\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsTestStartRegex();

    [GeneratedRegex(
        @"\b(?:expect|assert)\s*\(|\bassert\.",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsAssertionRegex();

    [GeneratedRegex(
        @"^\s*func\s+Test[A-Za-z0-9_]*\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GoTestStartRegex();

    [GeneratedRegex(
        @"\b(?:t\.(?:Error|Errorf|Fatal|Fatalf|Fail|FailNow)|assert\.|require\.)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GoAssertionRegex();

    [GeneratedRegex(
        @"^\s*(?:async\s+)?def\s+test_[A-Za-z0-9_]*\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PythonTestStartRegex();

    [GeneratedRegex(
        @"\b(?:assert\b|self\.assert|pytest\.raises\b)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PythonAssertionRegex();

    [GeneratedRegex(
        @"\b(?:jest|vi)\.mock\s*\(\s*['""](?<target>[^'""]+)['""]",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsMockCallRegex();

    [GeneratedRegex(
        @"(?:@|\bunittest\.mock\.)patch\s*\(\s*['""](?<target>[^'""]+)['""]",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PythonPatchRegex();
}
