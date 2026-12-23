namespace AgentSdk.StageGates;

/// <summary>
/// Matches normalized relative file paths against simple glob patterns (<c>*</c>, <c>**</c>, <c>?</c>).
/// </summary>
internal static class GlobMatcher
{
    public static string NormalizePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        string normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    public static bool IsMatchAny(string path, IReadOnlyList<string> globs, out string? matchedGlob)
    {
        string normalizedPath = NormalizePath(path);
        foreach (string glob in globs)
        {
            if (IsMatchNormalized(normalizedPath, NormalizePath(glob)))
            {
                matchedGlob = glob;
                return true;
            }
        }

        matchedGlob = null;
        return false;
    }

    public static bool IsMatch(string path, string glob)
    {
        return IsMatchNormalized(NormalizePath(path), NormalizePath(glob));
    }

    private static bool IsMatchNormalized(string path, string pattern)
    {
        return MatchCore(path.AsSpan(), pattern.AsSpan());
    }

    private static bool MatchCore(ReadOnlySpan<char> path, ReadOnlySpan<char> pattern)
    {
        int p = 0;
        int g = 0;
        int starPatternIndex = -1;
        int starPathIndex = -1;
        bool starMatchesSlash = false;

        while (p < path.Length)
        {
            if (g < pattern.Length && TryAdvancePattern(path, pattern, ref p, ref g, ref starPatternIndex, ref starPathIndex, ref starMatchesSlash))
            {
                continue;
            }

            if (starPatternIndex != -1 && (starMatchesSlash || path[starPathIndex] != '/'))
            {
                starPathIndex++;
                p = starPathIndex;
                g = starPatternIndex;
                continue;
            }

            return false;
        }

        return ConsumeTrailingWildcards(pattern, g) == pattern.Length;
    }

    private static bool TryAdvancePattern(
        ReadOnlySpan<char> path,
        ReadOnlySpan<char> pattern,
        ref int p,
        ref int g,
        ref int starPatternIndex,
        ref int starPathIndex,
        ref bool starMatchesSlash)
    {
        if (g + 1 < pattern.Length && pattern[g] == '*' && pattern[g + 1] == '*')
        {
            g = AdvanceDoubleStar(pattern, g);
            starPatternIndex = g;
            starPathIndex = p;
            starMatchesSlash = true;
            return true;
        }

        if (pattern[g] == '*')
        {
            g++;
            starPatternIndex = g;
            starPathIndex = p;
            starMatchesSlash = false;
            return true;
        }

        if ((pattern[g] == '?' && path[p] != '/')
            || char.ToUpperInvariant(pattern[g]) == char.ToUpperInvariant(path[p]))
        {
            p++;
            g++;
            return true;
        }

        return false;
    }

    private static int ConsumeTrailingWildcards(ReadOnlySpan<char> pattern, int index)
    {
        while (index < pattern.Length)
        {
            if (index + 1 < pattern.Length && pattern[index] == '*' && pattern[index + 1] == '*')
            {
                index = AdvanceDoubleStar(pattern, index);
                continue;
            }

            if (pattern[index] == '*')
            {
                index++;
                continue;
            }

            break;
        }

        return index;
    }

    private static int AdvanceDoubleStar(ReadOnlySpan<char> pattern, int index)
    {
        index += 2;
        if (index < pattern.Length && pattern[index] == '/')
        {
            index++;
        }

        return index;
    }
}
