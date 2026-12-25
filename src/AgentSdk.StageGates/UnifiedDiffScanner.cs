using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentSdk.StageGates;

/// <summary>
/// Provides streaming, allocation-light helpers for parsing unified git diff headers,
/// quoted git paths, and hunk headers.
/// </summary>
internal static partial class UnifiedDiffScanner
{
    public static bool IsDeletedFileMode(ReadOnlySpan<char> line) =>
        line.StartsWith("deleted file mode ", StringComparison.Ordinal);

    public static bool TryParseRenameFrom(ReadOnlySpan<char> line, out string? oldPath)
    {
        oldPath = null;
        if (!line.StartsWith("rename from ", StringComparison.Ordinal))
        {
            return false;
        }

        string raw = UnquoteIfQuoted(line["rename from ".Length..].Trim());
        oldPath = string.IsNullOrEmpty(raw) ? null : GlobMatcher.NormalizePath(raw);
        return true;
    }

    public static bool TryParseRenameTo(ReadOnlySpan<char> line, out string? newPath)
    {
        newPath = null;
        if (!line.StartsWith("rename to ", StringComparison.Ordinal))
        {
            return false;
        }

        string raw = UnquoteIfQuoted(line["rename to ".Length..].Trim());
        newPath = string.IsNullOrEmpty(raw) ? null : GlobMatcher.NormalizePath(raw);
        return true;
    }

    public static bool IsHunkHeader(ReadOnlySpan<char> line) =>
        line.StartsWith("@@ ", StringComparison.Ordinal);

    public static bool TryParseGitHeader(
        ReadOnlySpan<char> line,
        out string? oldPath,
        out string? newPath)
    {
        oldPath = null;
        newPath = null;

        if (!line.StartsWith("diff --git ", StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> rest = line["diff --git ".Length..].TrimStart();
        if (TryReadGitPath(rest, out string oldRaw, out int oldConsumed))
        {
            ReadOnlySpan<char> second = rest[oldConsumed..].TrimStart();
            if (TryReadGitPath(second, out string newRaw, out _))
            {
                oldPath = StripDiffPrefix(oldRaw, "a/");
                newPath = StripDiffPrefix(newRaw, "b/");
            }
        }

        return true;
    }

    public static bool TryParseOldFileHeader(ReadOnlySpan<char> line, out string? oldPath)
    {
        oldPath = null;
        if (!line.StartsWith("--- ", StringComparison.Ordinal))
        {
            return false;
        }

        string rawPath = UnquoteIfQuoted(line[4..].Trim());
        if (!string.Equals(rawPath, "/dev/null", StringComparison.Ordinal))
        {
            oldPath = StripDiffPrefix(rawPath, "a/");
        }

        return true;
    }

    public static bool TryParseNewFileHeader(
        ReadOnlySpan<char> line,
        out string? newPath,
        out bool isDeleted)
    {
        newPath = null;
        isDeleted = false;
        if (!line.StartsWith("+++ ", StringComparison.Ordinal))
        {
            return false;
        }

        string rawPath = UnquoteIfQuoted(line[4..].Trim());
        if (string.Equals(rawPath, "/dev/null", StringComparison.Ordinal))
        {
            isDeleted = true;
            return true;
        }

        newPath = StripDiffPrefix(rawPath, "b/");
        return true;
    }

    public static bool TryParseHunkHeader(ReadOnlySpan<char> line, out int newStart)
    {
        newStart = 0;
        if (!IsHunkHeader(line))
        {
            return false;
        }

        Match hunkMatch = HunkHeaderRegex().Match(line.ToString());
        if (hunkMatch.Success && int.TryParse(
                hunkMatch.Groups["newStart"].Value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int parsed))
        {
            newStart = parsed;
            return true;
        }

        return false;
    }

    public static bool TryReadGitPath(ReadOnlySpan<char> input, out string path, out int consumed)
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

    public static string UnquoteIfQuoted(ReadOnlySpan<char> raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && TryReadGitPath(raw, out string unquoted, out _))
        {
            return unquoted;
        }

        return raw.ToString();
    }

    public static char UnescapeGitChar(ReadOnlySpan<char> input, ref int index)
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

    public static string StripDiffPrefix(string path, string prefix)
    {
        string normalized = GlobMatcher.NormalizePath(path);
        return normalized.StartsWith(prefix, StringComparison.Ordinal)
            ? normalized[prefix.Length..]
            : normalized;
    }

    [GeneratedRegex(
        @"^@@ -\d+(?:,\d+)? \+(?<newStart>\d+)(?:,\d+)? @@",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex HunkHeaderRegex();
}
