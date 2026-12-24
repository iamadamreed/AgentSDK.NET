using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Semver;

namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// SemVer range matcher backed by <c>Semver</c> supporting npm range syntax including
/// <c>&gt;=</c>, <c>&gt;</c>, <c>&lt;=</c>, <c>&lt;</c>, <c>^</c>, <c>~</c>, <c>||</c>,
/// hyphen ranges, x-ranges, exact versions, and space-separated AND ranges.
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

        if (!TryParseSemVersion(version, out SemVersion? actual))
        {
            return false;
        }

        string normalizedRange = NormalizeRangeTokens(range);
        if (!SemVersionRange.TryParseNpm(normalizedRange, includeAllPrerelease: true, out SemVersionRange? semRange)
            || semRange is null)
        {
            return false;
        }

        return semRange.Contains(actual);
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
        if (TryParseSemVersion(input, out SemVersion? parsed)
            && parsed.Major <= int.MaxValue
            && parsed.Minor <= int.MaxValue
            && parsed.Patch <= int.MaxValue)
        {
            major = (int)parsed.Major;
            minor = (int)parsed.Minor;
            patch = (int)parsed.Patch;
            preRelease = parsed.IsPrerelease ? parsed.Prerelease : null;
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
                    if (TryParseSemVersion(candidate, out _))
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

    private static bool TryParseSemVersion(string input, [NotNullWhen(true)] out SemVersion? version)
    {
        version = null;
        if (!TryNormalizeCandidate(input, out string normalized))
        {
            return false;
        }

        return SemVersion.TryParse(normalized, SemVersionStyles.Strict, out version);
    }

    private static bool TryNormalizeCandidate(string input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string s = input.Trim();
        if (s[0] is 'v' or 'V')
        {
            s = s[1..];
        }

        string buildSuffix = string.Empty;
        int plusIdx = s.IndexOf('+', StringComparison.Ordinal);
        if (plusIdx >= 0)
        {
            buildSuffix = s[plusIdx..];
            s = s[..plusIdx];
        }

        string preSuffix = string.Empty;
        int dashIdx = s.IndexOf('-', StringComparison.Ordinal);
        if (dashIdx >= 0)
        {
            preSuffix = s[dashIdx..];
            if (preSuffix.Length <= 1)
            {
                return false;
            }

            s = s[..dashIdx];
        }

        if (!TryNormalizeCoreSegments(s, out string core))
        {
            return false;
        }

        normalized = string.Concat(core, preSuffix, buildSuffix);
        return true;
    }

    private static bool TryNormalizeCoreSegments(string numericPart, out string core)
    {
        core = string.Empty;
        string[] segments = numericPart.Split('.');
        if (segments.Length == 0)
        {
            return false;
        }

        foreach (string segment in segments)
        {
            if (!TryParseNonNegativeInt(segment, out _))
            {
                return false;
            }
        }

        core = segments.Length switch
        {
            1 => string.Concat(segments[0], ".0.0"),
            2 => string.Concat(segments[0], ".", segments[1], ".0"),
            3 => numericPart,
            _ => string.Concat(segments[0], ".", segments[1], ".", segments[2]),
        };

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

    private static string NormalizeRangeTokens(string range)
    {
        StringBuilder sb = new(range.Length);
        int i = 0;
        while (i < range.Length)
        {
            if (range[i] is 'v' or 'V'
                && i + 1 < range.Length
                && char.IsAsciiDigit(range[i + 1])
                && (i == 0 || range[i - 1] is ' ' or '\t' or '>' or '<' or '=' or '^' or '~' or '|' or '-'))
            {
                i++;
                continue;
            }

            sb.Append(range[i]);
            i++;
        }

        return sb.ToString();
    }
}
