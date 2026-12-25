using System.Text.RegularExpressions;

namespace AgentSdk.Abstractions.Security;

/// <summary>
/// Zero-dependency, AOT-safe scrubber that redacts common API keys, authorization headers, bearer/basic/token
/// credentials, private keys, URL userinfo, and sensitive query parameters from text.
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
        result = SensitiveHeaderRegex().Replace(result, "${prefix}" + RedactedPlaceholder);
        result = AuthHeaderRegex().Replace(result, "${prefix}" + RedactedPlaceholder);
        result = BearerTokenRegex().Replace(result, "Bearer " + RedactedPlaceholder);
        result = BasicTokenRegex().Replace(result, "${scheme} " + RedactedPlaceholder);
        result = TokenAuthRegex().Replace(result, "${scheme} " + RedactedPlaceholder);
        result = UrlUserInfoRegex().Replace(result, "${scheme}" + RedactedPlaceholder + "@");
        result = SensitiveQueryParamRegex().Replace(result, "${prefix}" + RedactedPlaceholder);
        result = ApiKeyRegex().Replace(result, RedactedPlaceholder);
        return result;
    }

    [GeneratedRegex(
        "-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----[\\s\\S]*?-----END (?:[A-Z0-9]+ )*PRIVATE KEY-----",
        LinearOptions)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(
        "\\b(?<prefix>(?:Proxy-Authorization|X-Api-Key|X-Auth-Token|Api-?Key)[\"']?\\s*[:=]\\s*[\"']?)(?:(?:Bearer|Basic|Token)\\s+)?[^\\s\\r\\n,;\"'&]+",
        LinearOptions | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveHeaderRegex();

    [GeneratedRegex(
        "\\b(?<prefix>Authorization[\"']?\\s*[:=]\\s*[\"']?(?:Basic|Token|Bearer)\\s+)[^\\s\\r\\n,;\"'&]+",
        LinearOptions | RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(
        "Bearer\\s+[A-Za-z0-9._~+/=-]+",
        LinearOptions | RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        "\\b(?<scheme>[Bb][Aa][Ss][Ii][Cc])\\s+(?:[A-Za-z0-9+/=_-]*[0-9+/=_-][A-Za-z0-9+/=_-]*|[A-Za-z0-9+/=_-]*[a-z][A-Z][A-Za-z0-9+/=_-]*|[A-Z0-9+/=_-]{8,})",
        LinearOptions)]
    private static partial Regex BasicTokenRegex();

    [GeneratedRegex(
        "\\b(?<scheme>[Tt][Oo][Kk][Ee][Nn])\\s+(?:[A-Za-z0-9._~+/=-]*[0-9._~+/=-][A-Za-z0-9._~+/=-]*|[A-Za-z0-9._~+/=-]{16,})",
        LinearOptions)]
    private static partial Regex TokenAuthRegex();

    [GeneratedRegex(
        "(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^\\s/@]+@",
        LinearOptions)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(
        "(?<prefix>(?:^|[?&;\\s\"'(\\[])(?:access_token|api_key|token|client_secret|password|key|sig|x-amz-signature)=)(?:\\[REDACTED\\]|[^&#\\s\"'<>\\)\\]]+)",
        LinearOptions | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveQueryParamRegex();

    [GeneratedRegex(
        "sk-[A-Za-z0-9_-]{16,}|AKIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[A-Za-z0-9-]{16,}",
        LinearOptions)]
    private static partial Regex ApiKeyRegex();
}
