using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.FileSystemGlobbing;

namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Unified path glob matcher supporting <c>*</c>, <c>**</c>, and <c>?</c> wildcards
/// backed by <see cref="Matcher"/> for standard patterns and a bounded non-backtracking regex
/// fallback for single-character <c>?</c> wildcards.
/// </summary>
public static class PathGlobMatcher
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Normalizes a relative path by converting backslashes to forward slashes, trimming whitespace,
    /// stripping repeated leading <c>./</c> prefixes, and trimming leading slashes.
    /// </summary>
    /// <param name="path">The input path or glob pattern.</param>
    /// <returns>The normalized relative path.</returns>
    public static string NormalizePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        string normalized = path.Replace('\\', '/').Trim();
        while (true)
        {
            string trimmed = normalized.TrimStart('/');
            if (trimmed.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = trimmed[2..];
            }
            else
            {
                return trimmed;
            }
        }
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

        return IsMatchNormalized(NormalizePath(path), NormalizePath(glob), comparison);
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

        string normalizedPath = NormalizePath(path);
        if (normalizedPath.Length > 0)
        {
            foreach (string glob in globs)
            {
                if (IsMatchNormalized(normalizedPath, NormalizePath(glob), comparison))
                {
                    matchedGlob = glob;
                    return true;
                }
            }
        }

        matchedGlob = null;
        return false;
    }

    private static bool IsMatchNormalized(string normalizedPath, string normalizedGlob, StringComparison comparison)
    {
        if (normalizedPath.Length == 0 || normalizedGlob.Length == 0)
        {
            return false;
        }

        if (normalizedGlob.Contains('?', StringComparison.Ordinal))
        {
            return IsMatchWithQuestionMark(normalizedPath, normalizedGlob, comparison);
        }

        Matcher matcher = new(comparison);
        matcher.AddInclude(normalizedGlob);
        return matcher.Match(normalizedPath).HasMatches;
    }

    private static bool IsMatchWithQuestionMark(string normalizedPath, string normalizedGlob, StringComparison comparison)
    {
        RegexOptions options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
        if (comparison == StringComparison.OrdinalIgnoreCase)
        {
            options |= RegexOptions.IgnoreCase;
        }

        string pattern = GlobToRegex(normalizedGlob);
        Regex regex = new(pattern, options, RegexTimeout);
        return regex.IsMatch(normalizedPath);
    }

    private static string GlobToRegex(string glob)
    {
        StringBuilder sb = new(glob.Length * 2 + 4);
        sb.Append('^');

        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return sb.ToString();
    }
}
