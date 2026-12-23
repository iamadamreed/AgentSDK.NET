using AgentSdk.Abstractions.Harness;

namespace AgentSdk.Harness.Claude;

internal static class ClaudeToolClassifier
{
    public static CanonicalToolKind Classify(string? rawToolName)
    {
        if (string.IsNullOrWhiteSpace(rawToolName))
        {
            return CanonicalToolKind.Unknown;
        }

        if (rawToolName.StartsWith("mcp__", StringComparison.Ordinal))
        {
            return CanonicalToolKind.McpTool;
        }

        return rawToolName switch
        {
            "Read" => CanonicalToolKind.FileRead,
            "Grep" or "Glob" => CanonicalToolKind.FileSearch,
            "Edit" or "Write" or "NotebookEdit" => CanonicalToolKind.FileWrite,
            "Bash" => CanonicalToolKind.ShellExec,
            "WebFetch" => CanonicalToolKind.WebFetch,
            "WebSearch" => CanonicalToolKind.WebSearch,
            _ => CanonicalToolKind.Unknown,
        };
    }
}
