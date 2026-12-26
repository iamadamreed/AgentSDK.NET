namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Builds minimal, deterministic <c>PATH</c> environment values for isolated host probes and git invocations.
/// </summary>
internal static class SafeEnvironmentBuilder
{
    private static readonly string[] s_unixSystemBinDirectories =
    [
        "/usr/local/bin",
        "/usr/bin",
        "/bin",
    ];

    internal static string BuildSafePath(string? executablePath = null, string? extraDirectory = null)
    {
        List<string> entries = [];
        HashSet<string> seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        AddIfValid(extraDirectory, entries, seen);

        string? exeDir = !string.IsNullOrWhiteSpace(executablePath) && Path.IsPathRooted(executablePath)
            ? Path.GetDirectoryName(executablePath)
            : null;
        AddIfValid(exeDir, entries, seen);

        if (OperatingSystem.IsWindows())
        {
            AddIfValid(Environment.SystemDirectory, entries, seen);
        }
        else
        {
            foreach (string systemDir in s_unixSystemBinDirectories)
            {
                AddIfValid(systemDir, entries, seen);
            }
        }

        return string.Join(Path.PathSeparator, entries);
    }

    private static void AddIfValid(string? directory, List<string> entries, HashSet<string> seen)
    {
        if (!string.IsNullOrWhiteSpace(directory) && seen.Add(directory))
        {
            entries.Add(directory);
        }
    }
}
