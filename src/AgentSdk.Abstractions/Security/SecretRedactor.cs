using System.Text.RegularExpressions;

namespace AgentSdk.Abstractions.Security;

/// <summary>
/// Zero-dependency, AOT-safe scrubber that redacts common API keys, bearer tokens, private keys, and URL credentials from text.
/// </summary>
public static partial class SecretRedactor
{
    private const string RedactedPlaceholder = "[REDACTED]";
    private const RegexOptions LinearOptions =
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture;

    /// <summary>
    /// Redacts known secret formats from <paramref name="input"/>.
    /// </summary>
    /// <param name="input">The raw text to scrub, or <see langword="null"/>.</param>
    /// <returns>The scrubbed text, or <see cref="string.Empty"/> when <paramref name="input"/> is <see langword="null"/> or empty.</returns>
    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        string result = PemPrivateKeyRegex().Replace(input, RedactedPlaceholder);
        result = BearerTokenRegex().Replace(result, "Bearer " + RedactedPlaceholder);
        result = UrlUserInfoRegex().Replace(result, "${scheme}" + RedactedPlaceholder + "@");
        result = ApiKeyRegex().Replace(result, RedactedPlaceholder);
        return result;
    }

    [GeneratedRegex(
        "-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----[\\s\\S]*?-----END (?:[A-Z0-9]+ )*PRIVATE KEY-----",
        LinearOptions)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(
        "Bearer\\s+[A-Za-z0-9._~+/=-]+",
        LinearOptions | RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        "(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^\\s/@:]+:[^\\s/@]+@",
        LinearOptions)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(
        "sk-[A-Za-z0-9_-]{16,}|AKIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[A-Za-z0-9-]{16,}",
        LinearOptions)]
    private static partial Regex ApiKeyRegex();
}
