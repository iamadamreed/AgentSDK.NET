using System.Text.RegularExpressions;

namespace AgentSdk.StageGates;

/// <summary>
/// Language-aware test-integrity and <c>.gitattributes</c> diff-hiding analyzer for
/// <see cref="DiffRatchetStageGate"/>.
/// </summary>
internal static partial class DiffTestIntegrityAnalyzer
{
    private static readonly HashSet<string> BinaryAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".tiff",
        ".pdf", ".zip", ".gz", ".bz2", ".xz", ".tar", ".7z",
        ".dll", ".exe", ".so", ".dylib", ".pdb", ".bin", ".pb",
        ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".mp3", ".mp4", ".wav", ".mov", ".avi", ".ogg",
    };

    public static bool IsTestFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized = GlobMatcher.NormalizePath(path);
        string fileName = Path.GetFileName(normalized);
        string ext = Path.GetExtension(fileName);

        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith("Test.cs", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith("Spec.cs", StringComparison.OrdinalIgnoreCase);
        }

        if (ext.Equals(".go", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase);
        }

        if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase);
        }

        if (IsJsTsExtension(ext))
        {
            return fileName.Contains(".test.", StringComparison.OrdinalIgnoreCase)
                || fileName.Contains(".spec.", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/__tests__/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("__tests__/", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static bool IsGitAttributesFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fileName = Path.GetFileName(GlobMatcher.NormalizePath(path));
        return fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ContainsSkipMarker(ReadOnlySpan<char> content, string? path)
    {
        ReadOnlySpan<char> trimmed = content.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
        {
            return false;
        }

        string ext = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetExtension(path);

        if (ext.Equals(".go", StringComparison.OrdinalIgnoreCase))
        {
            return GoSkipRegex().IsMatch(content);
        }

        if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            return PythonSkipRegex().IsMatch(content);
        }

        if (IsJsTsExtension(ext))
        {
            return JsSkipRegex().IsMatch(content);
        }

        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return CSharpSkipRegex().IsMatch(content);
        }

        return CSharpSkipRegex().IsMatch(content)
            || JsSkipRegex().IsMatch(content)
            || PythonSkipRegex().IsMatch(content);
    }

    public static bool IsTrivialAssertion(string content, string? path)
    {
        string trimmed = content.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#'))
        {
            return false;
        }

        string ext = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetExtension(path);
        if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            return PythonTrivialAssertRegex().IsMatch(trimmed);
        }

        if (IsJsTsExtension(ext))
        {
            return JsTrivialAssertRegex().IsMatch(trimmed);
        }

        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return CSharpTrivialAssertRegex().IsMatch(trimmed);
        }

        return CSharpTrivialAssertRegex().IsMatch(trimmed)
            || JsTrivialAssertRegex().IsMatch(trimmed)
            || PythonTrivialAssertRegex().IsMatch(trimmed);
    }

    public static bool TryDetectMockReplacesUnit(string content, string? path, out string? sutName)
    {
        sutName = null;
        if (!IsTestFile(path))
        {
            return false;
        }

        string trimmed = content.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#'))
        {
            return false;
        }

        string? candidate = ExtractSutName(path!);
        if (string.IsNullOrEmpty(candidate) || candidate.Length < 3)
        {
            return false;
        }

        string ext = Path.GetExtension(path!);
        bool matched = ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
            ? IsCSharpMockOfSut(content, candidate)
            : IsJsTsExtension(ext)
                ? IsJsMockOfSut(content, candidate)
                : ext.Equals(".py", StringComparison.OrdinalIgnoreCase) && IsPythonMockOfSut(content, candidate);

        if (matched)
        {
            sutName = candidate;
            return true;
        }

        return false;
    }

    public static bool IsGitAttributesHidingSourceDiff(string content)
    {
        string trimmed = content.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
        {
            return false;
        }

        string[] tokens = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            return false;
        }

        string pattern = tokens[0];
        if (IsBinaryAssetPattern(pattern))
        {
            return false;
        }

        for (int i = 1; i < tokens.Length; i++)
        {
            if (tokens[i].Equals("-diff", StringComparison.OrdinalIgnoreCase)
                || tokens[i].Equals("binary", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static void AnalyzeAddedTestBodies(
        string path,
        IReadOnlyList<(int? Line, string Content)> addedLines,
        List<GateFinding> findings)
    {
        if (!IsTestFile(path) || addedLines.Count == 0)
        {
            return;
        }

        string ext = Path.GetExtension(path);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            CheckCSharpZeroAssertionBodies(path, addedLines, findings);
        }
        else if (IsJsTsExtension(ext))
        {
            CheckBraceTestBodies(path, addedLines, JsTestStartRegex(), JsAssertionRegex(), findings);
        }
        else if (ext.Equals(".go", StringComparison.OrdinalIgnoreCase))
        {
            CheckBraceTestBodies(path, addedLines, GoTestStartRegex(), GoAssertionRegex(), findings);
        }
        else if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            CheckPythonZeroAssertionBodies(path, addedLines, findings);
        }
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

    private static string? ExtractSutName(string path)
    {
        string fileName = Path.GetFileName(path);
        string ext = Path.GetExtension(fileName);
        string stem = Path.GetFileNameWithoutExtension(fileName);

        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string suffix in new[] { "Tests", "Test", "Spec" })
            {
                if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
                {
                    return stem[..^suffix.Length];
                }
            }
        }
        else if (ext.Equals(".go", StringComparison.OrdinalIgnoreCase) && stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase))
        {
            return stem[..^"_test".Length];
        }
        else if (ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
        {
            if (stem.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
            {
                return stem["test_".Length..];
            }

            if (stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase))
            {
                return stem[..^"_test".Length];
            }
        }
        else if (IsJsTsExtension(ext))
        {
            foreach (string marker in new[] { ".test", ".spec" })
            {
                int idx = stem.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    return stem[..idx];
                }
            }
        }

        return null;
    }

    private static bool IsCSharpMockOfSut(string content, string sutName)
    {
        foreach (string prefix in new[] { "new Mock<", "Substitute.For<", "A.Fake<", "Mock.Of<" })
        {
            int idx = content.IndexOf(prefix, StringComparison.Ordinal);
            while (idx >= 0)
            {
                ReadOnlySpan<char> after = content.AsSpan(idx + prefix.Length).TrimStart();
                if (after.StartsWith(sutName, StringComparison.Ordinal)
                    && after.Length > sutName.Length
                    && after[sutName.Length] is '>' or ',' or ' ')
                {
                    return true;
                }

                idx = content.IndexOf(prefix, idx + prefix.Length, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static bool IsJsMockOfSut(string content, string sutName)
    {
        foreach (Match match in JsMockCallRegex().Matches(content))
        {
            string target = match.Groups["target"].Value;
            string leaf = Path.GetFileNameWithoutExtension(target.Replace('\\', '/'));
            if (leaf.Equals(sutName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPythonMockOfSut(string content, string sutName)
    {
        foreach (Match match in PythonPatchRegex().Matches(content))
        {
            string target = match.Groups["target"].Value;
            int lastDot = target.LastIndexOf('.');
            string leaf = lastDot >= 0 ? target[(lastDot + 1)..] : target;
            if (leaf.Equals(sutName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBinaryAssetPattern(string pattern)
    {
        string ext = Path.GetExtension(pattern);
        return !string.IsNullOrEmpty(ext) && BinaryAssetExtensions.Contains(ext);
    }

    private static bool IsJsTsExtension(string ext) =>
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
