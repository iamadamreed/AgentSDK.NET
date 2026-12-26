namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Zero-allocation path glob matcher supporting <c>*</c>, <c>**</c>, and <c>?</c> wildcards
/// over normalized <see cref="ReadOnlySpan{T}"/> segments.
/// </summary>
public static class PathGlobMatcher
{
    /// <summary>
    /// Normalizes a relative path by converting backslashes to forward slashes, trimming whitespace,
    /// stripping repeated leading <c>./</c> prefixes, and trimming leading slashes.
    /// </summary>
    /// <param name="path">The input path or glob pattern.</param>
    /// <returns>The normalized relative path.</returns>
    public static string NormalizePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        ReadOnlySpan<char> trimmed = NormalizePathSpan(path.AsSpan());
        if (trimmed.IsEmpty)
        {
            return string.Empty;
        }

        if (!trimmed.Contains('\\'))
        {
            return trimmed.Length == path.Length ? path : trimmed.ToString();
        }

        return string.Create(trimmed.Length, trimmed, static (dest, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                char c = src[i];
                dest[i] = c == '\\' ? '/' : c;
            }
        });
    }

    /// <summary>
    /// Determines whether <paramref name="path"/> matches <paramref name="glob"/>.
    /// </summary>
    /// <param name="path">The candidate file path.</param>
    /// <param name="glob">The glob pattern.</param>
    /// <param name="comparison">The string comparison used during matching.</param>
    /// <returns><see langword="true"/> if matched; otherwise <see langword="false"/>.</returns>
    public static bool IsMatch(
        string path,
        string glob,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(glob);

        ReadOnlySpan<char> normalizedPath = NormalizePathSpan(path.AsSpan());
        ReadOnlySpan<char> normalizedGlob = NormalizePathSpan(glob.AsSpan());
        return IsMatchNormalized(normalizedPath, normalizedGlob, comparison);
    }

    /// <summary>
    /// Determines whether <paramref name="path"/> matches any pattern in <paramref name="globs"/>.
    /// </summary>
    /// <param name="path">The candidate file path.</param>
    /// <param name="globs">The collection of glob patterns.</param>
    /// <param name="matchedGlob">The first matching pattern from <paramref name="globs"/>, or <see langword="null"/>.</param>
    /// <param name="comparison">The string comparison used during matching.</param>
    /// <returns><see langword="true"/> if any glob matched; otherwise <see langword="false"/>.</returns>
    public static bool IsMatchAny(
        string path,
        IReadOnlyList<string> globs,
        out string? matchedGlob,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(globs);

        ReadOnlySpan<char> normalizedPath = NormalizePathSpan(path.AsSpan());
        if (!normalizedPath.IsEmpty)
        {
            for (int i = 0; i < globs.Count; i++)
            {
                string glob = globs[i];
                if (IsMatchNormalized(normalizedPath, NormalizePathSpan(glob.AsSpan()), comparison))
                {
                    matchedGlob = glob;
                    return true;
                }
            }
        }

        matchedGlob = null;
        return false;
    }

    private static ReadOnlySpan<char> NormalizePathSpan(ReadOnlySpan<char> span)
    {
        span = span.Trim();
        while (!span.IsEmpty)
        {
            while (!span.IsEmpty && span[0] is '/' or '\\')
            {
                span = span[1..];
            }

            if (span.Length >= 2 && span[0] == '.' && span[1] is '/' or '\\')
            {
                span = span[2..];
            }
            else
            {
                break;
            }
        }

        return span;
    }

    private static bool IsMatchNormalized(
        ReadOnlySpan<char> path,
        ReadOnlySpan<char> glob,
        StringComparison comparison)
    {
        if (path.IsEmpty || glob.IsEmpty)
        {
            return false;
        }

        bool ignoreCase = comparison is StringComparison.OrdinalIgnoreCase
            or StringComparison.InvariantCultureIgnoreCase
            or StringComparison.CurrentCultureIgnoreCase;

        return MatchGlob(path, glob, ignoreCase);
    }

    private static bool MatchGlob(ReadOnlySpan<char> path, ReadOnlySpan<char> glob, bool ignoreCase)
    {
        int pi = 0;
        int gi = 0;
        int starGi = -1;
        int starPi = -1;
        bool starMatchesSlash = false;

        while (pi < path.Length)
        {
            if (gi < glob.Length && NormalizeSlash(glob[gi]) == '*')
            {
                if (gi + 1 < glob.Length && NormalizeSlash(glob[gi + 1]) == '*')
                {
                    gi += 2;
                    if (gi < glob.Length && NormalizeSlash(glob[gi]) == '/')
                    {
                        return MatchDoubleStarSlash(path[pi..], glob[(gi + 1)..], ignoreCase);
                    }

                    starGi = gi;
                    starPi = pi;
                    starMatchesSlash = true;
                }
                else
                {
                    gi++;
                    starGi = gi;
                    starPi = pi;
                    starMatchesSlash = false;
                }
            }
            else if (gi < glob.Length && MatchChar(NormalizeSlash(path[pi]), NormalizeSlash(glob[gi]), ignoreCase))
            {
                pi++;
                gi++;
            }
            else if (starGi >= 0 && (starMatchesSlash || NormalizeSlash(path[starPi]) != '/'))
            {
                starPi++;
                pi = starPi;
                gi = starGi;
            }
            else
            {
                return false;
            }
        }

        return IsTrailingWildcardsOnly(glob[gi..]);
    }

    private static bool MatchDoubleStarSlash(ReadOnlySpan<char> path, ReadOnlySpan<char> restGlob, bool ignoreCase)
    {
        if (MatchGlob(path, restGlob, ignoreCase))
        {
            return true;
        }

        for (int i = 0; i < path.Length; i++)
        {
            if (NormalizeSlash(path[i]) == '/' && MatchGlob(path[(i + 1)..], restGlob, ignoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTrailingWildcardsOnly(ReadOnlySpan<char> tail)
    {
        int i = 0;
        while (i < tail.Length)
        {
            if (NormalizeSlash(tail[i]) != '*')
            {
                return false;
            }

            i++;
            if (i < tail.Length && NormalizeSlash(tail[i]) == '*')
            {
                i++;
                if (i < tail.Length && NormalizeSlash(tail[i]) == '/')
                {
                    i++;
                }
            }
        }

        return true;
    }

    private static char NormalizeSlash(char c) => c == '\\' ? '/' : c;

    private static bool MatchChar(char pathChar, char globChar, bool ignoreCase)
    {
        if (globChar == '?')
        {
            return pathChar != '/';
        }

        if (pathChar == globChar)
        {
            return true;
        }

        return ignoreCase && char.ToUpperInvariant(pathChar) == char.ToUpperInvariant(globChar);
    }
}
