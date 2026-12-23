using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Resolves harness CLI executables against explicit candidate paths and the host <c>PATH</c>,
/// returning the final symlink target path.
/// </summary>
/// <remarks>
/// Following symlinks to their final real path ensures drivers can launch versioned or shim-installed CLIs
/// reliably even after isolating <c>HOME</c> and clearing the child environment's inherited <c>PATH</c>.
/// </remarks>
public static class ExecutableResolver
{
    private static readonly string[] s_defaultWindowsExtensions = [".exe", ".cmd", ".bat", ".com"];

    /// <summary>
    /// Resolves the final executable path for <paramref name="executableName"/>.
    /// </summary>
    /// <param name="provider">Provider identifier reported in <see cref="CliNotFoundException"/> if missing.</param>
    /// <param name="executableName">Executable file name or absolute path.</param>
    /// <param name="candidatePaths">Optional ordered candidate file paths checked before <c>PATH</c>.</param>
    /// <param name="searchPath">Optional host <c>PATH</c> override captured before isolating <c>HOME</c>.</param>
    /// <returns>The resolved final filesystem path after following symlinks.</returns>
    /// <exception cref="CliNotFoundException">Thrown when no executable file can be located.</exception>
    public static string Resolve(
        AgentProviderId provider,
        string executableName,
        IReadOnlyList<string>? candidatePaths = null,
        string? searchPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);

        if (Path.IsPathRooted(executableName) && TryResolveExecutable(executableName, out string? directPath))
        {
            return directPath;
        }

        if (candidatePaths is not null)
        {
            foreach (string candidate in candidatePaths)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && TryResolveExecutable(candidate, out string? candidateResolved))
                {
                    return candidateResolved;
                }
            }
        }

        string effectivePath = searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (effectivePath.Length > 0)
        {
            string[] directories = effectivePath.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            IReadOnlyList<string> probeNames = GetProbeNames(executableName);
            foreach (string directory in directories)
            {
                foreach (string probeName in probeNames)
                {
                    string candidate = Path.Combine(directory, probeName);
                    if (TryResolveExecutable(candidate, out string? resolved))
                    {
                        return resolved;
                    }
                }
            }
        }

        throw new CliNotFoundException(provider, executableName);
    }

    private static List<string> GetProbeNames(string executableName)
    {
        if (!OperatingSystem.IsWindows() || Path.HasExtension(executableName))
        {
            return [executableName];
        }

        string pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? string.Empty;
        string[] extensions = pathExt.Length > 0
            ? pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : s_defaultWindowsExtensions;

        List<string> names = new(extensions.Length + 1) { executableName };
        foreach (string ext in extensions)
        {
            names.Add(string.Concat(executableName, ext));
        }

        return names;
    }

    private static bool TryResolveExecutable(string candidatePath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? resolvedPath)
    {
        resolvedPath = null;
        if (!File.Exists(candidatePath))
        {
            return false;
        }

        try
        {
            FileInfo info = new(candidatePath);
            FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
            string finalPath = Path.GetFullPath(target is not null ? target.FullName : info.FullName);

            if (!File.Exists(finalPath))
            {
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode mode = File.GetUnixFileMode(finalPath);
                const UnixFileMode executeMask = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if ((mode & executeMask) == UnixFileMode.None)
                {
                    return false;
                }
            }

            resolvedPath = finalPath;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
