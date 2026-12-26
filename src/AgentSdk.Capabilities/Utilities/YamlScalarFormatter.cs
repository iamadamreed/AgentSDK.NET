namespace AgentSdk.Capabilities.Utilities;

internal static class YamlScalarFormatter
{
    public static string Format(string value)
    {
        string singleLine = value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
        string escaped = singleLine.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return string.Concat("\"", escaped, "\"");
    }
}
