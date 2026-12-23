using System.Globalization;

namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Non-backtracking SemVer range matcher supporting <c>&gt;=</c>, <c>&gt;</c>, <c>&lt;=</c>, <c>&lt;</c>,
/// <c>^</c>, <c>~</c>, exact versions, and space-separated AND ranges.
/// </summary>
public static class SemVerRangeMatcher
{
    /// <summary>
    /// Determines whether <paramref name="version"/> satisfies <paramref name="range"/>.
    /// </summary>
    /// <param name="version">The candidate version string (e.g. <c>"10.0.100"</c> or <c>"v2.47.1"</c>).</param>
    /// <param name="range">The range constraint, or <see langword="null"/>/empty/<c>"*"</c> to match any version.</param>
    /// <returns><see langword="true"/> if the version matches all constraints in the range; otherwise <see langword="false"/>.</returns>
    public static bool IsMatch(string version, string? range)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(range) || string.Equals(range.Trim(), "*", StringComparison.Ordinal))
        {
            return true;
        }

        if (!TryParseVersion(version, out ParsedVersion actual))
        {
            return false;
        }

        List<string> tokens = TokenizeAndTerms(range);
        if (tokens.Count == 0)
        {
            return true;
        }

        foreach (string token in tokens)
        {
            if (!EvaluateTerm(actual, token))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Attempts to parse a semantic version string into major, minor, patch, and optional pre-release parts.
    /// </summary>
    /// <param name="input">The raw version string.</param>
    /// <param name="major">The parsed major component.</param>
    /// <param name="minor">The parsed minor component.</param>
    /// <param name="patch">The parsed patch component.</param>
    /// <param name="preRelease">The optional pre-release identifier without leading hyphen.</param>
    /// <returns><see langword="true"/> if parsing succeeded; otherwise <see langword="false"/>.</returns>
    public static bool TryParseVersion(
        string input,
        out int major,
        out int minor,
        out int patch,
        out string? preRelease)
    {
        if (TryParseVersion(input, out ParsedVersion parsed))
        {
            major = parsed.Major;
            minor = parsed.Minor;
            patch = parsed.Patch;
            preRelease = parsed.PreRelease;
            return true;
        }

        major = 0;
        minor = 0;
        patch = 0;
        preRelease = null;
        return false;
    }

    internal static string? ExtractFirstVersion(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        int i = 0;
        while (i < output.Length)
        {
            if (char.IsAsciiDigit(output[i]))
            {
                int start = i;
                int dotCount = 0;
                while (i < output.Length && (char.IsAsciiDigit(output[i]) || output[i] == '.'))
                {
                    if (output[i] == '.')
                    {
                        dotCount++;
                    }

                    i++;
                }

                // Consume optional pre-release suffix like -preview.1 or -rc.2
                if (i < output.Length && output[i] == '-')
                {
                    int preStart = i;
                    i++;
                    bool hasPreChar = false;
                    while (i < output.Length && (char.IsAsciiLetterOrDigit(output[i]) || output[i] is '.' or '-'))
                    {
                        hasPreChar = true;
                        i++;
                    }

                    if (!hasPreChar)
                    {
                        i = preStart;
                    }
                }

                if (dotCount >= 1)
                {
                    string candidate = output[start..i].TrimEnd('.');
                    if (TryParseVersion(candidate, out _))
                    {
                        return candidate;
                    }
                }
            }
            else
            {
                i++;
            }
        }

        return null;
    }

    private static List<string> TokenizeAndTerms(string range)
    {
        string[] rawParts = range.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> terms = [];
        for (int i = 0; i < rawParts.Length; i++)
        {
            string part = rawParts[i];
            if ((part is ">=" or ">" or "<=" or "<" or "=" or "^" or "~") && i + 1 < rawParts.Length)
            {
                terms.Add(string.Concat(part, rawParts[i + 1]));
                i++;
            }
            else
            {
                terms.Add(part);
            }
        }

        return terms;
    }

    private static bool EvaluateTerm(ParsedVersion actual, string term)
    {
        if (string.IsNullOrWhiteSpace(term) || string.Equals(term, "*", StringComparison.Ordinal))
        {
            return true;
        }

        if (term.StartsWith(">=", StringComparison.Ordinal))
        {
            return TryParseVersion(term[2..], out ParsedVersion target) && Compare(actual, target) >= 0;
        }

        if (term.StartsWith("<=", StringComparison.Ordinal))
        {
            return TryParseVersion(term[2..], out ParsedVersion target) && Compare(actual, target) <= 0;
        }

        if (term.StartsWith('>'))
        {
            return TryParseVersion(term[1..], out ParsedVersion target) && Compare(actual, target) > 0;
        }

        if (term.StartsWith('<'))
        {
            return TryParseVersion(term[1..], out ParsedVersion target) && Compare(actual, target) < 0;
        }

        if (term.StartsWith('^'))
        {
            return EvaluateCaret(actual, term[1..]);
        }

        if (term.StartsWith('~'))
        {
            return EvaluateTilde(actual, term[1..]);
        }

        string exact = term.StartsWith('=') ? term[1..] : term;
        return TryParseVersion(exact, out ParsedVersion exactTarget) && Compare(actual, exactTarget) == 0;
    }

    private static bool EvaluateCaret(ParsedVersion actual, string targetText)
    {
        if (!TryParseVersionWithParts(targetText, out ParsedVersion target, out _))
        {
            return false;
        }

        if (Compare(actual, target) < 0)
        {
            return false;
        }

        ParsedVersion upper;
        if (target.Major > 0)
        {
            upper = new ParsedVersion(target.Major + 1, 0, 0, null);
        }
        else if (target.Minor > 0)
        {
            upper = new ParsedVersion(0, target.Minor + 1, 0, null);
        }
        else
        {
            upper = new ParsedVersion(0, 0, target.Patch + 1, null);
        }

        return Compare(actual, upper) < 0;
    }

    private static bool EvaluateTilde(ParsedVersion actual, string targetText)
    {
        if (!TryParseVersionWithParts(targetText, out ParsedVersion target, out int partCount))
        {
            return false;
        }

        if (Compare(actual, target) < 0)
        {
            return false;
        }

        ParsedVersion upper = partCount == 1
            ? new ParsedVersion(target.Major + 1, 0, 0, null)
            : new ParsedVersion(target.Major, target.Minor + 1, 0, null);

        return Compare(actual, upper) < 0;
    }

    private static bool TryParseVersion(string input, out ParsedVersion version)
        => TryParseVersionWithParts(input, out version, out _);

    private static bool TryParseVersionWithParts(string input, out ParsedVersion version, out int partCount)
    {
        version = default;
        partCount = 0;

        string s = input.Trim();
        if (s.Length == 0)
        {
            return false;
        }

        if (s[0] is 'v' or 'V')
        {
            s = s[1..];
        }

        int plusIdx = s.IndexOf('+', StringComparison.Ordinal);
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }

        string? preRelease = null;
        int dashIdx = s.IndexOf('-', StringComparison.Ordinal);
        if (dashIdx >= 0)
        {
            preRelease = s[(dashIdx + 1)..];
            if (preRelease.Length == 0)
            {
                return false;
            }

            s = s[..dashIdx];
        }

        if (!TryParseNumericSegments(s, out int major, out int minor, out int patch, out partCount))
        {
            return false;
        }

        version = new ParsedVersion(major, minor, patch, preRelease);
        return true;
    }

    private static bool TryParseNumericSegments(
        string numericPart,
        out int major,
        out int minor,
        out int patch,
        out int partCount)
    {
        major = 0;
        minor = 0;
        patch = 0;
        partCount = 0;

        string[] segments = numericPart.Split('.');
        if (segments.Length == 0 || !TryParseNonNegativeInt(segments[0], out major))
        {
            return false;
        }

        if (segments.Length >= 2 && !TryParseNonNegativeInt(segments[1], out minor))
        {
            return false;
        }

        if (segments.Length >= 3 && !TryParseNonNegativeInt(segments[2], out patch))
        {
            return false;
        }

        for (int i = 3; i < segments.Length; i++)
        {
            if (!TryParseNonNegativeInt(segments[i], out _))
            {
                return false;
            }
        }

        partCount = Math.Min(segments.Length, 3);
        return true;
    }

    private static bool TryParseNonNegativeInt(string text, out int value)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0)
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static int Compare(ParsedVersion left, ParsedVersion right)
    {
        int cmp = left.Major.CompareTo(right.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = left.Minor.CompareTo(right.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = left.Patch.CompareTo(right.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        return ComparePreRelease(left.PreRelease, right.PreRelease);
    }

    private static int ComparePreRelease(string? left, string? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return 1;
        }

        if (right is null)
        {
            return -1;
        }

        string[] leftParts = left.Split('.');
        string[] rightParts = right.Split('.');
        int count = Math.Min(leftParts.Length, rightParts.Length);
        for (int i = 0; i < count; i++)
        {
            bool leftNum = int.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int li);
            bool rightNum = int.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int ri);
            int cmp = (leftNum, rightNum) switch
            {
                (true, true) => li.CompareTo(ri),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(leftParts[i], rightParts[i]),
            };

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private readonly record struct ParsedVersion(int Major, int Minor, int Patch, string? PreRelease);
}
