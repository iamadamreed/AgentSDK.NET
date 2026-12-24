using AgentSdk.Capabilities.Tools;

namespace AgentSdk.StageGates;

/// <summary>
/// Matches normalized relative file paths against glob patterns (<c>*</c>, <c>**</c>, <c>?</c>).
/// </summary>
internal static class GlobMatcher
{
    public static string NormalizePath(string path)
        => PathGlobMatcher.NormalizePath(path);

    public static bool IsMatchAny(string path, IReadOnlyList<string> globs, out string? matchedGlob)
        => PathGlobMatcher.IsMatchAny(path, globs, out matchedGlob, StringComparison.OrdinalIgnoreCase);

    public static bool IsMatch(string path, string glob)
        => PathGlobMatcher.IsMatch(path, glob, StringComparison.OrdinalIgnoreCase);
}
