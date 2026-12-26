using System.Text.Json;

namespace AgentSdk.Harness.Claude;

internal static class ClaudeDisallowedRuleMatcher
{
    private static readonly string[] s_shellSeparators = ["&&", "||", ";", "|", "\n"];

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
            foreach (string rawRule in disallowedTools)
            {
                if (string.IsNullOrWhiteSpace(rawRule))
                {
                    continue;
                }

                string rule = rawRule.Trim();
                if (MatchesRule(rawToolName, document.RootElement, rule))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    private static bool MatchesRule(string rawToolName, JsonElement inputRoot, string rule)
    {
        int openParen = rule.IndexOf('(', StringComparison.Ordinal);
        if (openParen <= 0 || !rule.EndsWith(')'))
        {
            return MatchesToolNamePattern(rawToolName, rule);
        }

        string ruleTool = rule[..openParen].Trim();
        if (!MatchesToolNamePattern(rawToolName, ruleTool))
        {
            return false;
        }

        string pattern = NormalizeRulePattern(rule[(openParen + 1)..^1].Trim());
        if (pattern.Length == 0)
        {
            return true;
        }

        return MatchesInputValuesAgainstPattern(inputRoot, pattern);
    }

    private static bool MatchesToolNamePattern(string rawToolName, string rulePattern)
    {
        if (rulePattern.EndsWith('*'))
        {
            return rawToolName.StartsWith(rulePattern[..^1], StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(rawToolName, rulePattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRulePattern(string inner) =>
        inner.EndsWith(":*", StringComparison.Ordinal)
            ? inner[..^2].TrimEnd()
            : inner;

    private static bool MatchesInputValuesAgainstPattern(JsonElement inputRoot, string pattern)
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

    private static bool MatchesProperty(JsonElement obj, ReadOnlySpan<byte> propertyName, string pattern, bool splitShell) =>
        obj.TryGetProperty(propertyName, out JsonElement val)
        && val.ValueKind == JsonValueKind.String
        && MatchesCandidateValue(val.GetString(), pattern, splitShell);

    private static bool MatchesCandidateValue(string? value, string pattern, bool splitShell)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (MatchesGlobOrPrefix(trimmed, pattern))
        {
            return true;
        }

        if (!splitShell)
        {
            return false;
        }

        string[] segments = trimmed.Split(s_shellSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments)
        {
            if (MatchesGlobOrPrefix(segment, pattern))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesGlobOrPrefix(string candidate, string pattern)
    {
        if (pattern.EndsWith('*'))
        {
            string prefix = pattern[..^1];
            return candidate.StartsWith(prefix, StringComparison.Ordinal)
                || string.Equals(candidate, prefix.TrimEnd(), StringComparison.Ordinal);
        }

        return candidate.Equals(pattern, StringComparison.Ordinal)
            || candidate.StartsWith(pattern + " ", StringComparison.Ordinal);
    }
}
