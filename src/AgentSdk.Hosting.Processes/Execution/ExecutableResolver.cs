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

        bool isExplicitPath = Path.IsPathRooted(executableName)
            || executableName.Contains(Path.DirectorySeparatorChar)
            || executableName.Contains(Path.AltDirectorySeparatorChar);
        if (isExplicitPath)
        {
            foreach (string probe in GetProbeNames(executableName))
            {
                if (TryResolveExecutable(probe, out string? directPath))
                {
                    return directPath;
                }
            }

            throw new CliNotFoundException(provider, executableName);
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
        if (effectivePath.Length > 0 && TryResolveFromSearchPath(executableName, effectivePath, out string? pathResolved))
        {
            return pathResolved;
        }

        throw new CliNotFoundException(provider, executableName);
    }

    private static bool TryResolveFromSearchPath(
        string executableName,
        string effectivePath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? resolvedPath)
    {
        resolvedPath = null;
        string? shimFallback = null;
        string[] directories = effectivePath.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IReadOnlyList<string> probeNames = GetProbeNames(executableName);
        foreach (string directory in directories)
        {
            foreach (string probeName in probeNames)
            {
                string candidate = Path.Combine(directory, probeName);
                if (!TryResolveExecutable(candidate, out string? resolved))
                {
                    continue;
                }

                if (!OperatingSystem.IsWindows() && IsHomeReferencingShellShim(resolved))
                {
                    shimFallback ??= resolved;
                    continue;
                }

                resolvedPath = resolved;
                return true;
            }
        }

        if (shimFallback is not null)
        {
            resolvedPath = shimFallback;
            return true;
        }

        return false;
    }

    private static bool IsHomeReferencingShellShim(string path)
    {
        try
        {
            FileInfo info = new(path);
            if (info.Length == 0 || info.Length > 64 * 1024)
            {
                return false;
            }

            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[Math.Min((int)info.Length, 4096)];
            int read = stream.Read(header);
            if (read < 2 || header[0] != (byte)'#' || header[1] != (byte)'!')
            {
                return false;
            }

            ReadOnlySpan<byte> content = header[..read];
            int lineEnd = content.IndexOf((byte)'\n');
            ReadOnlySpan<byte> shebang = lineEnd >= 0 ? content[..lineEnd] : content;
            bool isPosixShell = shebang.IndexOf("/bin/sh"u8) >= 0
                || shebang.IndexOf("/bin/bash"u8) >= 0
                || shebang.IndexOf("env sh"u8) >= 0
                || shebang.IndexOf("env bash"u8) >= 0;

            return isPosixShell && (content.IndexOf("$HOME"u8) >= 0 || content.IndexOf("${HOME}"u8) >= 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static List<string> GetProbeNames(string executableName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [executableName];
        }

        string pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? string.Empty;
        string[] rawExtensions = pathExt.Length > 0
            ? pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : s_defaultWindowsExtensions;

        List<string> extensions = new(rawExtensions.Length);
        string existingExtension = Path.GetExtension(executableName);
        bool hasExecutableExtension = false;
        foreach (string raw in rawExtensions)
        {
            string normalized = raw.StartsWith('.') ? raw : string.Concat(".", raw);
            extensions.Add(normalized);
            if (existingExtension.Length > 0 && string.Equals(existingExtension, normalized, StringComparison.OrdinalIgnoreCase))
            {
                hasExecutableExtension = true;
            }
        }

        if (hasExecutableExtension)
        {
            return [executableName];
        }

        List<string> names = new(extensions.Count + 1) { executableName };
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
