using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Security;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Enforces workspace root containment, symlink canonicalization, container runtime socket denials,
/// and protected-path glob checks for file tool invocations.
/// </summary>
internal sealed class WorkspacePathGuard
{
    private static readonly string[] DefaultProtectedPaths =
    [
        ".git/**",
        ".claude/**",
        ".gemini/**",
        ".vscode/**",
    ];

    private readonly bool _allowContainerRuntimeSockets;
    private readonly string _normalizedWorkingDir;
    private readonly string _workingDirWithSeparator;
    private readonly StringComparison _pathComparison;
    private readonly string[] _protectedPathGlobs;

    public WorkspacePathGuard(
        ToolPolicySpec policy,
        string workingDirectory,
        bool allowContainerRuntimeSockets)
    {
        _allowContainerRuntimeSockets = allowContainerRuntimeSockets;
        _normalizedWorkingDir = Path.TrimEndingDirectorySeparator(ResolveCanonicalPathSafe(workingDirectory));
        _workingDirWithSeparator = string.Concat(_normalizedWorkingDir, Path.DirectorySeparatorChar);
        _pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        _protectedPathGlobs = NormalizeProtectedGlobs(policy);
    }

    public ToolPermissionDecision ValidatePath(string rawPath, ToolCapability capability)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return capability == ToolCapability.FileWrite
                ? Deny("Fail-closed: FileWrite target path cannot be empty.")
                : new ToolPermissionDecision(Allowed: true);
        }

        string candidate;
        try
        {
            string combined = Path.IsPathRooted(rawPath)
                ? rawPath
                : Path.Combine(_normalizedWorkingDir, rawPath);
            candidate = ResolveCanonicalPath(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return Deny($"Invalid path '{rawPath}': {ex.Message}");
        }

        if (!_allowContainerRuntimeSockets
            && (TouchesContainerRuntimeSocket(rawPath) || TouchesContainerRuntimeSocket(candidate)))
        {
            return Deny($"Access to container runtime socket path '{rawPath}' is denied.");
        }

        bool isInsideWorkspace = string.Equals(candidate, _normalizedWorkingDir, _pathComparison)
            || candidate.StartsWith(_workingDirWithSeparator, _pathComparison);

        if (!isInsideWorkspace)
        {
            return Deny($"Path '{rawPath}' escapes working directory boundary.");
        }

        return CheckProtectedPaths(candidate);
    }

    private ToolPermissionDecision CheckProtectedPaths(string candidate)
    {
        if (_protectedPathGlobs.Length == 0
            || string.Equals(candidate, _normalizedWorkingDir, _pathComparison))
        {
            return new ToolPermissionDecision(Allowed: true);
        }

        string relative = Path.GetRelativePath(_normalizedWorkingDir, candidate).Replace('\\', '/');
        if (relative.Length == 0)
        {
            return new ToolPermissionDecision(Allowed: true);
        }

        if (PathGlobMatcher.IsMatchAny(relative, _protectedPathGlobs, out _, _pathComparison))
        {
            return Deny($"Path '{relative}' matches a protected path pattern.");
        }

        return new ToolPermissionDecision(Allowed: true);
    }

    private static bool TouchesContainerRuntimeSocket(string path)
    {
        ReadOnlySpan<char> remaining = path.AsSpan();
        while (!remaining.IsEmpty)
        {
            int sep = remaining.IndexOfAny('/', '\\');
            ReadOnlySpan<char> segment = sep >= 0 ? remaining[..sep] : remaining;
            if (IsContainerRuntimeSocketName(segment))
            {
                return true;
            }

            if (sep < 0)
            {
                break;
            }

            remaining = remaining[(sep + 1)..];
        }

        return false;
    }

    private static bool IsContainerRuntimeSocketName(ReadOnlySpan<char> segment) =>
        segment.Equals("docker.sock", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("podman.sock", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("containerd.sock", StringComparison.OrdinalIgnoreCase);

    private static string ResolveCanonicalPathSafe(string path)
    {
        try
        {
            return ResolveCanonicalPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string ResolveCanonicalPath(string path)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(fullPath))
        {
            return Path.GetFullPath(path);
        }

        // Fast path: full path already exists (or is a direct symlink) — avoid allocating trailing segment stack.
        FileSystemInfo? directInfo = TryGetExistingOrLinkInfo(fullPath);
        if (directInfo is not null)
        {
            return directInfo.LinkTarget is null
                ? fullPath
                : ResolveLinkBase(directInfo, fullPath);
        }

        Stack<string> trailingSegments = new();
        string current = fullPath;

        while (true)
        {
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                return fullPath;
            }

            trailingSegments.Push(Path.GetFileName(current));
            current = Path.TrimEndingDirectorySeparator(parent);

            FileSystemInfo? info = TryGetExistingOrLinkInfo(current);
            if (info is not null)
            {
                string resolvedBase = info.LinkTarget is null ? current : ResolveLinkBase(info, current);
                while (trailingSegments.Count > 0)
                {
                    resolvedBase = Path.Combine(resolvedBase, trailingSegments.Pop());
                }

                return Path.GetFullPath(resolvedBase);
            }
        }
    }

    private static FileSystemInfo? TryGetExistingOrLinkInfo(string path)
    {
        FileInfo fileInfo = new(path);
        if (fileInfo.LinkTarget is not null || fileInfo.Exists)
        {
            return fileInfo;
        }

        DirectoryInfo dirInfo = new(path);
        if (dirInfo.LinkTarget is not null || dirInfo.Exists)
        {
            return dirInfo;
        }

        return null;
    }

    private static string ResolveLinkBase(FileSystemInfo info, string currentPath)
    {
        FileSystemInfo? finalTarget = info.ResolveLinkTarget(returnFinalTarget: true);
        if (finalTarget is not null)
        {
            return Path.GetFullPath(finalTarget.FullName);
        }

        string linkTarget = info.LinkTarget!;
        if (Path.IsPathRooted(linkTarget))
        {
            return Path.GetFullPath(linkTarget);
        }

        string? parent = Path.GetDirectoryName(currentPath);
        return Path.GetFullPath(parent is null ? linkTarget : Path.Combine(parent, linkTarget));
    }

    private static string[] NormalizeProtectedGlobs(ToolPolicySpec policy)
    {
        IEnumerable<string> source = policy.IncludeDefaultProtectedPaths
            ? DefaultProtectedPaths.Concat(policy.ProtectedPaths)
            : policy.ProtectedPaths;

        List<string> normalized = [];
        foreach (string rawGlob in source)
        {
            if (string.IsNullOrWhiteSpace(rawGlob))
            {
                continue;
            }

            string glob = PathGlobMatcher.NormalizePath(rawGlob);
            if (glob.Length > 0)
            {
                normalized.Add(glob);
            }
        }

        return [.. normalized];
    }

    private static ToolPermissionDecision Deny(string reason) => new(Allowed: false, Reason: reason);
}
