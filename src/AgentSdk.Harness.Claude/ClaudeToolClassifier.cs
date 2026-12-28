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
            "Grep" or "Glob" or "LS" => CanonicalToolKind.FileSearch,
            "Edit" or "Write" or "MultiEdit" or "NotebookEdit" => CanonicalToolKind.FileWrite,
            "Bash" => CanonicalToolKind.ShellExec,
            "WebFetch" => CanonicalToolKind.WebFetch,
            "WebSearch" => CanonicalToolKind.WebSearch,
            "ToolSearch" => CanonicalToolKind.ToolDiscovery,
            "Skill" => CanonicalToolKind.SkillInvoke,
            "Agent" or "Task" => CanonicalToolKind.Subagent,
            _ => CanonicalToolKind.Unknown,
        };
    }
}
