using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentSdk.Hosting.Processes.Execution.Native;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Shared owner-only directory creation, atomic restricted file/JSON persistence,
/// advisory lock file acquisition, zero-wipe secret deletion, and best-effort cleanup.
/// </summary>
internal static class SecureFileOperations
{
    private static readonly byte[] s_zeroBlock = new byte[4096];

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

    internal static async Task WriteRestrictedFileAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken ct = default)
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

        FileStream stream = new(path, options);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        ApplyOwnerOnlyFilePermissions(path);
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
            await WriteRestrictedFileAsync(tempPath, jsonBytes, ct).ConfigureAwait(false);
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

    internal static void ZeroAndDeleteSecrets(IReadOnlyList<string> secretFiles, string? secretsDirectory)
    {
        foreach (string path in secretFiles)
        {
            ZeroAndDeleteFile(path);
        }

        if (!string.IsNullOrEmpty(secretsDirectory))
        {
            try
            {
                if (Directory.Exists(secretsDirectory))
                {
                    Directory.Delete(secretsDirectory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup.
            }
        }
    }

    internal static void ZeroAndDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            long length = new FileInfo(path).Length;
            if (length > 0)
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Write, FileShare.None);
                long remaining = length;
                while (remaining > 0)
                {
                    int toWrite = (int)Math.Min(remaining, s_zeroBlock.Length);
                    stream.Write(s_zeroBlock, 0, toWrite);
                    remaining -= toWrite;
                }

                stream.Flush(flushToDisk: true);
            }

            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; never throw during process exit or dispose.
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
