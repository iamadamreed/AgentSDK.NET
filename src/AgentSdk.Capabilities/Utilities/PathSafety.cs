namespace AgentSdk.Capabilities.Utilities;

internal static class PathSafety
{
    public static void ValidateSafeSegment(string name, string kind, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
        if (name is "." or ".."
            || name.Contains('/', StringComparison.Ordinal)
            || name.Contains('\\', StringComparison.Ordinal)
            || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid {kind} '{name}'.", paramName);
        }
    }

    public static string EnsureChildPath(string rootDirectory, string childRelativePath)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        string combined = Path.GetFullPath(Path.Combine(fullRoot, childRelativePath));
        string rootWithSeparator = string.Concat(fullRoot, Path.DirectorySeparatorChar);
        StringComparison comparison = GetPathComparison();

        if (!combined.StartsWith(rootWithSeparator, comparison))
        {
            throw new ArgumentException($"Resolved path escapes root directory: '{childRelativePath}'.", nameof(childRelativePath));
        }

        return combined;
    }

    public static string EnsureSafeChildWritePath(string baseDirectory, string childName)
    {
        string targetPath = EnsureChildPath(baseDirectory, childName);
        EnsureNoSymlink(targetPath);
        return targetPath;
    }

    public static void EnsureNoSymlinkInChain(string rootDirectory, string targetPath)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        string current = Path.GetFullPath(targetPath);
        StringComparison comparison = GetPathComparison();

        while (!string.Equals(current, fullRoot, comparison))
        {
            EnsureNoSymlink(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    public static void EnsureNoSymlink(string path)
    {
        FileInfo fileInfo = new(path);
        if (fileInfo.LinkTarget is not null
            || (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidOperationException($"Refusing to write through symlink path '{path}'.");
        }

        DirectoryInfo dirInfo = new(path);
        if (dirInfo.LinkTarget is not null
            || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidOperationException($"Refusing to write through symlink directory '{path}'.");
        }
    }

    private static StringComparison GetPathComparison() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}
