using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentSdk.Hosting.Processes.Execution.Native;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Restricted directory creation, atomic owner-only JSON persistence, and advisory lock helpers for holder state.
/// </summary>
internal static class HolderFileSecurity
{
    internal const string MetadataFileName = "holder-meta.json";
    internal const string LaunchSpecFileName = "holder-spec.json";
    internal const string JournalFileName = "journal.agjf";
    internal const string LockFileName = "holder.lock";

    internal static void CreateRestrictedDirectory(string directoryPath)
    {
        WindowsSecretAcl.EnsureNotReparsePoint(directoryPath);

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directoryPath);
            WindowsSecretAcl.EnsureNotReparsePoint(directoryPath);
            WindowsSecretAcl.ApplyDirectoryAcl(directoryPath);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(directoryPath, mode);
        WindowsSecretAcl.EnsureNotReparsePoint(directoryPath);
        File.SetUnixFileMode(directoryPath, mode);
    }

    internal static async Task WriteAtomicRestrictedJsonAsync<T>(
        string targetPath,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        string fullPath = Path.GetFullPath(targetPath);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            CreateRestrictedDirectory(parentDir);
        }

        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

        try
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            FileStream stream = new(tempPath, options);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            ApplyOwnerOnlyFilePermissions(tempPath);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    internal static async Task<T?> TryReadJsonAsync<T>(
        string path,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync(stream, typeInfo, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    internal static FileStream? TryAcquireLockFile(string lockPath)
    {
        try
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            FileStream stream = new(lockPath, options);
            ApplyOwnerOnlyFilePermissions(lockPath);
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void ApplyOwnerOnlyFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsSecretAcl.ApplyFileAcl(path);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    internal static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }
}
