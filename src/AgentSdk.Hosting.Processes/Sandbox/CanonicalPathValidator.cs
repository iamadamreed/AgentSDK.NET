using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Resolves canonical filesystem paths via POSIX <c>realpath</c> (with managed fallback)
/// and validates directory ancestor chains against unexpected symlinks or reparse points,
/// while recognizing standard macOS system root aliases (<c>/var</c>, <c>/tmp</c>, <c>/etc</c>).
/// </summary>
public static partial class CanonicalPathValidator
{
    private const int RealpathBufferSize = 4096;

    /// <summary>
    /// Resolves <paramref name="path"/> to its canonical absolute path using native <c>realpath</c> on Unix
    /// when the target exists, falling back to resolving the deepest existing ancestor.
    /// </summary>
    /// <param name="path">The path to canonicalize.</param>
    /// <param name="treatAsMacOs">When <see langword="true"/>, normalizes macOS root aliases to <c>/private/...</c>. Defaults to the current OS.</param>
    /// <returns>The canonical absolute path without trailing directory separators (except root).</returns>
    public static string ResolveCanonicalPath(string path, bool? treatAsMacOs = null)
    {
        RejectInvalidCharacters(path, nameof(path));
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must not be empty or whitespace.", nameof(path));
        }

        string fullPath = TrimTrailingSeparators(Path.GetFullPath(path));
        bool isMacOs = treatAsMacOs ?? OperatingSystem.IsMacOS();

        string resolved = TryResolveWithFallback(fullPath);
        return isMacOs ? NormalizeMacOsSystemAlias(resolved) : resolved;
    }

    /// <summary>
    /// Validates that <paramref name="path"/> is a rooted directory path with no disallowed symlink or
    /// reparse-point ancestors, returning its canonical resolved path.
    /// </summary>
    /// <param name="path">The directory path to validate.</param>
    /// <param name="parameterName">Caller parameter name reported in validation errors.</param>
    /// <param name="allowMacOsSystemAliases">When <see langword="true"/>, permits standard macOS <c>/var</c>, <c>/tmp</c>, and <c>/etc</c> links to <c>/private/...</c>.</param>
    /// <returns>The validated canonical directory path.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is empty, relative, or contains control characters.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when <paramref name="path"/> or any existing ancestor is a disallowed symlink or reparse point.</exception>
    public static string ValidateDirectory(
        string path,
        string parameterName,
        bool allowMacOsSystemAliases = true)
    {
        return ValidateDirectoryCore(path, parameterName, allowMacOsSystemAliases, OperatingSystem.IsMacOS());
    }

    /// <summary>
    /// Validates both <paramref name="workingDirectory"/> and <paramref name="configDirectory"/> for
    /// canonical path resolution and disallowed ancestor symlinks.
    /// </summary>
    /// <param name="workingDirectory">The workspace working directory to validate.</param>
    /// <param name="configDirectory">The isolated configuration directory to validate.</param>
    /// <param name="allowMacOsSystemAliases">When <see langword="true"/>, permits standard macOS <c>/var</c>, <c>/tmp</c>, and <c>/etc</c> links to <c>/private/...</c>.</param>
    /// <returns>The canonical working and configuration directory paths.</returns>
    public static (string CanonicalWorkingDirectory, string CanonicalConfigDirectory) ValidateLaunchDirectories(
        string workingDirectory,
        string configDirectory,
        bool allowMacOsSystemAliases = true)
    {
        string canonicalWork = ValidateDirectory(workingDirectory, nameof(workingDirectory), allowMacOsSystemAliases);
        string canonicalConfig = ValidateDirectory(configDirectory, nameof(configDirectory), allowMacOsSystemAliases);
        return (canonicalWork, canonicalConfig);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="linkPath"/> and its resolved <paramref name="targetPath"/>
    /// correspond to one of the standard macOS system root aliases (<c>/var</c>, <c>/tmp</c>, or <c>/etc</c>).
    /// </summary>
    /// <param name="linkPath">The symlink path encountered during ancestor traversal.</param>
    /// <param name="targetPath">The resolved final target path of <paramref name="linkPath"/>.</param>
    /// <returns><see langword="true"/> for a legitimate macOS root alias; otherwise <see langword="false"/>.</returns>
    public static bool IsMacOsSystemRootAlias(string linkPath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(linkPath) || string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        string normalizedLink = TrimTrailingSeparators(linkPath.Replace('\\', '/'));
        string normalizedTarget = TrimTrailingSeparators(targetPath.Replace('\\', '/'));

        return (string.Equals(normalizedLink, "/var", StringComparison.Ordinal)
                && string.Equals(normalizedTarget, "/private/var", StringComparison.Ordinal))
            || (string.Equals(normalizedLink, "/tmp", StringComparison.Ordinal)
                && string.Equals(normalizedTarget, "/private/tmp", StringComparison.Ordinal))
            || (string.Equals(normalizedLink, "/etc", StringComparison.Ordinal)
                && string.Equals(normalizedTarget, "/private/etc", StringComparison.Ordinal));
    }

    internal static string ValidateDirectoryCore(
        string path,
        string parameterName,
        bool allowMacOsSystemAliases,
        bool isMacOs)
    {
        RejectInvalidCharacters(path, parameterName);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException($"{parameterName} must not be empty or whitespace.", parameterName);
        }

        if (!Path.IsPathRooted(path))
        {
            throw new ArgumentException($"{parameterName} must be an absolute rooted path: '{path}'.", parameterName);
        }

        string fullPath = TrimTrailingSeparators(Path.GetFullPath(path));
        foreach (string ancestor in EnumerateAncestorsTopDown(fullPath))
        {
            ValidateAncestorEntry(ancestor, fullPath, parameterName, allowMacOsSystemAliases, isMacOs);
        }

        return ResolveCanonicalPath(fullPath, isMacOs);
    }

    internal static string NormalizeMacOsSystemAlias(string path)
    {
        string normalized = TrimTrailingSeparators(path.Replace('\\', '/'));
        if (MatchesRootPrefix(normalized, "/var")
            || MatchesRootPrefix(normalized, "/tmp")
            || MatchesRootPrefix(normalized, "/etc"))
        {
            return string.Concat("/private", normalized);
        }

        return normalized;
    }

    private static void ValidateAncestorEntry(
        string ancestor,
        string fullPath,
        string parameterName,
        bool allowMacOsSystemAliases,
        bool isMacOs)
    {
        string? linkTarget = TryGetSymlinkOrReparseTarget(ancestor, out bool isReparsePoint);
        if (!isReparsePoint)
        {
            return;
        }

        if (allowMacOsSystemAliases && isMacOs && linkTarget is not null)
        {
            string resolvedTarget = Path.IsPathRooted(linkTarget)
                ? Path.GetFullPath(linkTarget)
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ancestor) ?? "/", linkTarget));
            if (IsMacOsSystemRootAlias(ancestor, resolvedTarget))
            {
                return;
            }
        }

        throw new UnauthorizedAccessException(
            $"Refusing to use {parameterName} path '{fullPath}': ancestor '{ancestor}' is a symlink or reparse point.");
    }

    private static string? TryGetSymlinkOrReparseTarget(string path, out bool isReparsePoint)
    {
        isReparsePoint = false;
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) == FileAttributes.None)
            {
                return null;
            }

            isReparsePoint = true;
            FileSystemInfo? info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : File.Exists(path)
                    ? new FileInfo(path)
                    : null;
            return info?.LinkTarget;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static List<string> EnumerateAncestorsTopDown(string fullPath)
    {
        List<string> ancestors = [];
        string? root = Path.GetPathRoot(fullPath);
        string current = fullPath;

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.Ordinal))
        {
            ancestors.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = TrimTrailingSeparators(parent);
        }

        ancestors.Reverse();
        return ancestors;
    }

    private static string TryResolveWithFallback(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            string? native = TryNativeRealpath(fullPath);
            if (native is not null)
            {
                return TrimTrailingSeparators(native);
            }
        }

        List<string> missingSegments = [];
        string current = fullPath;
        string? root = Path.GetPathRoot(fullPath);

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.Ordinal))
        {
            if (Path.Exists(current))
            {
                string resolvedBase = ResolveExistingPath(current);
                for (int i = missingSegments.Count - 1; i >= 0; i--)
                {
                    resolvedBase = Path.Combine(resolvedBase, missingSegments[i]);
                }

                return TrimTrailingSeparators(Path.GetFullPath(resolvedBase));
            }

            string name = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(name))
            {
                missingSegments.Add(name);
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = TrimTrailingSeparators(parent);
        }

        return fullPath;
    }

    private static string ResolveExistingPath(string existingPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            string? native = TryNativeRealpath(existingPath);
            if (native is not null)
            {
                return TrimTrailingSeparators(native);
            }
        }

        try
        {
            FileSystemInfo? resolved = Directory.Exists(existingPath)
                ? Directory.ResolveLinkTarget(existingPath, returnFinalTarget: true)
                : File.Exists(existingPath)
                    ? File.ResolveLinkTarget(existingPath, returnFinalTarget: true)
                    : null;

            return resolved is not null
                ? TrimTrailingSeparators(Path.GetFullPath(resolved.FullName))
                : existingPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return existingPath;
        }
    }

    private static unsafe string? TryNativeRealpath(string path)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(RealpathBufferSize);
        try
        {
            fixed (byte* bufferPtr = buffer)
            {
                IntPtr result = NativeRealpath(path, bufferPtr);
                if (result == IntPtr.Zero)
                {
                    return null;
                }

                int nullIndex = buffer.AsSpan(0, RealpathBufferSize).IndexOf((byte)0);
                int length = nullIndex >= 0 ? nullIndex : RealpathBufferSize;
                return Encoding.UTF8.GetString(buffer, 0, length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string TrimTrailingSeparators(string path)
    {
        string? root = Path.GetPathRoot(path);
        string result = path;
        while (result.Length > 1
            && (result[^1] == '/' || result[^1] == '\\')
            && !string.Equals(result, root, StringComparison.Ordinal))
        {
            result = result[..^1];
        }

        return result;
    }

    private static bool MatchesRootPrefix(string path, string root) =>
        string.Equals(path, root, StringComparison.Ordinal)
        || (path.Length > root.Length
            && path.StartsWith(root, StringComparison.Ordinal)
            && path[root.Length] == '/');

    private static void RejectInvalidCharacters(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (value.Contains('\0', StringComparison.Ordinal)
            || value.Contains('\r', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("Paths must not contain NUL, CR, or LF characters.", paramName);
        }
    }

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial IntPtr NativeRealpath(string path, byte* resolvedPath);
}
