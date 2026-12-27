using System.Buffers;
using System.Text.Json;

namespace AgentSdk.Harness.Claude;

internal static class ClaudeDisallowedRuleMatcher
{
    private static readonly SearchValues<char> s_shellSeparatorFirstChars = SearchValues.Create("&|;\n");

    public static string? FindMatchingRule(
        string rawToolName,
        string modifiedInputJson,
        IReadOnlyList<string> disallowedTools)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(modifiedInputJson);
        }
        catch (JsonException)
        {
            return "<invalid-json-updatedInput>";
        }

        using (document)
        {
            ReadOnlySpan<char> toolNameSpan = rawToolName.AsSpan();
            foreach (string rawRule in disallowedTools)
            {
                if (string.IsNullOrWhiteSpace(rawRule))
                {
                    continue;
                }

                ReadOnlySpan<char> rule = rawRule.AsSpan().Trim();
                if (MatchesRule(toolNameSpan, document.RootElement, rule))
                {
                    return rule.Length == rawRule.Length ? rawRule : rule.ToString();
                }
            }
        }

        return null;
    }

    private static bool MatchesRule(ReadOnlySpan<char> rawToolName, JsonElement inputRoot, ReadOnlySpan<char> rule)
    {
        int openParen = rule.IndexOf('(');
        if (openParen <= 0 || !rule.EndsWith(')'))
        {
            return MatchesToolNamePattern(rawToolName, rule);
        }

        ReadOnlySpan<char> ruleTool = rule[..openParen].Trim();
        if (!MatchesToolNamePattern(rawToolName, ruleTool))
        {
            return false;
        }

        ReadOnlySpan<char> pattern = NormalizeRulePattern(rule[(openParen + 1)..^1].Trim());
        if (pattern.Length == 0)
        {
            return true;
        }

        return MatchesInputValuesAgainstPattern(inputRoot, pattern);
    }

    private static bool MatchesToolNamePattern(ReadOnlySpan<char> rawToolName, ReadOnlySpan<char> rulePattern)
    {
        if (rulePattern.EndsWith('*'))
        {
            return rawToolName.StartsWith(rulePattern[..^1], StringComparison.OrdinalIgnoreCase);
        }

        return rawToolName.Equals(rulePattern, StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> NormalizeRulePattern(ReadOnlySpan<char> inner) =>
        inner.EndsWith(":*", StringComparison.Ordinal)
            ? inner[..^2].TrimEnd()
            : inner;

    private static bool MatchesInputValuesAgainstPattern(JsonElement inputRoot, ReadOnlySpan<char> pattern)
    {
        if (inputRoot.ValueKind == JsonValueKind.String)
        {
            return MatchesCandidateValue(inputRoot.GetString(), pattern, splitShell: true);
        }

        if (inputRoot.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (MatchesProperty(inputRoot, "command"u8, pattern, splitShell: true)
            || MatchesProperty(inputRoot, "cmd"u8, pattern, splitShell: true))
        {
            return true;
        }

        return MatchesProperty(inputRoot, "file_path"u8, pattern, splitShell: false)
            || MatchesProperty(inputRoot, "path"u8, pattern, splitShell: false)
            || MatchesProperty(inputRoot, "url"u8, pattern, splitShell: false)
            || MatchesProperty(inputRoot, "pattern"u8, pattern, splitShell: false);
    }

    private static bool MatchesProperty(JsonElement obj, ReadOnlySpan<byte> propertyName, ReadOnlySpan<char> pattern, bool splitShell) =>
        obj.TryGetProperty(propertyName, out JsonElement val)
        && val.ValueKind == JsonValueKind.String
        && MatchesCandidateValue(val.GetString(), pattern, splitShell);

    private static bool MatchesCandidateValue(string? value, ReadOnlySpan<char> pattern, bool splitShell)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        if (MatchesGlobOrPrefix(trimmed, pattern))
        {
            return true;
        }

        if (!splitShell)
        {
            return false;
        }

        ReadOnlySpan<char> remaining = trimmed;
        while (TryFindNextShellSeparator(remaining, out int idx, out int sepLen))
        {
            ReadOnlySpan<char> segment = remaining[..idx].Trim();
            if (!segment.IsEmpty && MatchesGlobOrPrefix(segment, pattern))
            {
                return true;
            }

            remaining = remaining[(idx + sepLen)..];
        }

        ReadOnlySpan<char> tail = remaining.Trim();
        return !tail.IsEmpty && MatchesGlobOrPrefix(tail, pattern);
    }

    private static bool TryFindNextShellSeparator(ReadOnlySpan<char> remaining, out int index, out int separatorLength)
    {
        int searchOffset = 0;
        while (searchOffset < remaining.Length)
        {
            int rel = remaining[searchOffset..].IndexOfAny(s_shellSeparatorFirstChars);
            if (rel < 0)
            {
                break;
            }

            int idx = searchOffset + rel;
            char ch = remaining[idx];
            if (ch == '&')
            {
                if (idx + 1 < remaining.Length && remaining[idx + 1] == '&')
                {
                    index = idx;
                    separatorLength = 2;
                    return true;
                }

                // Single '&' is not in the separator set; keep scanning within the current segment.
                searchOffset = idx + 1;
                continue;
            }

            index = idx;
            separatorLength = ch == '|' && idx + 1 < remaining.Length && remaining[idx + 1] == '|' ? 2 : 1;
            return true;
        }

        index = -1;
        separatorLength = 0;
        return false;
    }

    private static bool MatchesGlobOrPrefix(ReadOnlySpan<char> candidate, ReadOnlySpan<char> pattern)
    {
        if (pattern.EndsWith('*'))
        {
            ReadOnlySpan<char> prefix = pattern[..^1];
            return candidate.StartsWith(prefix, StringComparison.Ordinal)
                || candidate.Equals(prefix.TrimEnd(), StringComparison.Ordinal);
        }

        return candidate.Equals(pattern, StringComparison.Ordinal)
            || (candidate.StartsWith(pattern, StringComparison.Ordinal)
                && candidate.Length > pattern.Length
                && candidate[pattern.Length] == ' ');
    }
}
