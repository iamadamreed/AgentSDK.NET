using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution.Native;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Filesystem-backed <see cref="IAccountCredentialStore"/> storing isolated provider profile directories
/// under <c>&lt;rootDirectory&gt;/&lt;provider&gt;/&lt;accountId&gt;/</c>.
/// </summary>
public sealed class DirectoryProfileAccountStore : IAccountCredentialStore
{
    private const string AuthFileName = "auth.json";
    private const string VersionFileName = "version.txt";

    private static readonly Encoding s_utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly string _rootDirectory;
    private readonly string _rootDirectoryPrefix;
    private readonly TimeProvider _timeProvider;
    private readonly StringComparison _pathComparison;
    private readonly Lock _commitLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="DirectoryProfileAccountStore"/> class.
    /// </summary>
    /// <param name="rootDirectory">Root directory containing per-provider account profile subdirectories.</param>
    /// <param name="timeProvider">Optional clock used when minting optimistic-concurrency version tokens.</param>
    public DirectoryProfileAccountStore(string rootDirectory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        string fullPath = Path.GetFullPath(rootDirectory);
        string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _rootDirectory = trimmed.Length == 0 ? fullPath : trimmed;
        _rootDirectoryPrefix = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    /// <inheritdoc />
    public ValueTask<AccountAuthMaterial?> ResolveAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AccountAuthMaterial?>(ct);
        }

        string accountDir = ResolveAndValidateAccountDirectory(provider.Value, accountId.Value);
        if (!Directory.Exists(accountDir))
        {
            return ValueTask.FromResult<AccountAuthMaterial?>(null);
        }

        string? versionTag = ReadVersionTagIfPresent(accountDir);
        AccountAuthMaterial material = new()
        {
            Provider = provider,
            AccountId = accountId,
            Kind = AccountAuthKind.ManagedProfileDirectory,
            ProfileDirectory = accountDir,
            VersionTag = versionTag,
        };

        return ValueTask.FromResult<AccountAuthMaterial?>(material);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AccountId>> ListAccountsAsync(
        AgentProviderId provider,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IReadOnlyList<AccountId>>(ct);
        }

        string providerDir = ResolveAndValidateProviderDirectory(provider.Value);
        if (!Directory.Exists(providerDir))
        {
            return ValueTask.FromResult<IReadOnlyList<AccountId>>([]);
        }

        List<AccountId> accounts = [];
        foreach (string childDir in Directory.EnumerateDirectories(providerDir))
        {
            string name = Path.GetFileName(childDir);
            if (!IsValidSlug(name) || !IsValidAccountIdentifier(name))
            {
                continue;
            }

            string fullChild = Path.GetFullPath(childDir);
            EnsureContained(fullChild);
            if (IsReparsePoint(fullChild))
            {
                continue;
            }

            accounts.Add(new AccountId(name));
        }

        accounts.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        return ValueTask.FromResult<IReadOnlyList<AccountId>>(accounts);
    }

    /// <inheritdoc />
    public ValueTask<bool> TryCommitRefreshedAsync(
        AccountAuthMaterial updated,
        string? expectedVersionTag,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updated);

        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(ct);
        }

        string accountDir = ResolveAndValidateAccountDirectory(updated.Provider.Value, updated.AccountId.Value);

        lock (_commitLock)
        {
            if (!Directory.Exists(accountDir))
            {
                return ValueTask.FromResult(false);
            }

            WindowsSecretAcl.EnsureNotReparsePoint(accountDir);

            string? currentVersion = ReadVersionTagIfPresent(accountDir);
            if (!string.Equals(currentVersion, expectedVersionTag, StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }

            if (!updated.SecretBytes.IsEmpty)
            {
                string authPath = Path.Combine(accountDir, AuthFileName);
                EnsureContained(authPath);
                WindowsSecretAcl.EnsureNotReparsePoint(authPath);
                WriteSecretFileAtomically(authPath, updated.SecretBytes.Span);
            }

            string newVersion = $"v{_timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";
            string versionPath = Path.Combine(accountDir, VersionFileName);
            EnsureContained(versionPath);
            WindowsSecretAcl.EnsureNotReparsePoint(versionPath);
            WriteSecretFileAtomically(versionPath, s_utf8NoBom.GetBytes(newVersion));

            return ValueTask.FromResult(true);
        }
    }

    private string ResolveAndValidateProviderDirectory(string providerSlug)
    {
        ValidateSlug(providerSlug, nameof(providerSlug));
        WindowsSecretAcl.EnsureNotReparsePoint(_rootDirectory);

        string providerDir = Path.GetFullPath(Path.Combine(_rootDirectory, providerSlug));
        EnsureContained(providerDir);
        WindowsSecretAcl.EnsureNotReparsePoint(providerDir);
        return providerDir;
    }

    private string ResolveAndValidateAccountDirectory(string providerSlug, string accountSlug)
    {
        string providerDir = ResolveAndValidateProviderDirectory(providerSlug);
        ValidateSlug(accountSlug, nameof(accountSlug));

        string accountDir = Path.GetFullPath(Path.Combine(providerDir, accountSlug));
        EnsureContained(accountDir);
        WindowsSecretAcl.EnsureNotReparsePoint(accountDir);
        return accountDir;
    }

    private void EnsureContained(string fullPath)
    {
        if (!fullPath.StartsWith(_rootDirectoryPrefix, _pathComparison))
        {
            throw new UnauthorizedAccessException($"Resolved profile path escapes configured root directory '{_rootDirectory}'.");
        }
    }

    private static string? ReadVersionTagIfPresent(string accountDir)
    {
        string versionPath = Path.Combine(accountDir, VersionFileName);
        if (!File.Exists(versionPath))
        {
            return null;
        }

        WindowsSecretAcl.EnsureNotReparsePoint(versionPath);
        string text = File.ReadAllText(versionPath, s_utf8NoBom).Trim();
        return text.Length == 0 ? null : text;
    }

    private static void WriteSecretFileAtomically(string targetPath, ReadOnlySpan<byte> payload)
    {
        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (FileStream stream = new(tempPath, options))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }

            if (OperatingSystem.IsWindows())
            {
                WindowsSecretAcl.ApplyFileAcl(tempPath);
            }
            else
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            DeleteTempFileQuietly(tempPath);
            throw;
        }
    }

    private static void DeleteTempFileQuietly(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Ignore secondary temp cleanup error.
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != FileAttributes.None;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void ValidateSlug(string slug, string paramName)
    {
        if (!IsValidSlug(slug))
        {
            throw new ArgumentException($"Invalid directory slug '{slug}'.", paramName);
        }
    }

    private static bool IsValidSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug)
            || string.Equals(slug, ".", StringComparison.Ordinal)
            || string.Equals(slug, "..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char ch in slug)
        {
            bool valid = ch is '.' or '_' or '-'
                || ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'z'
                || ch is >= 'A' and <= 'Z';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidAccountIdentifier(string value)
    {
        if (value.Length == 0 || value.Length > IdentifierGuard.MaxLength)
        {
            return false;
        }

        foreach (char ch in value)
        {
            bool valid = ch is '-' or '_'
                || ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'z'
                || ch is >= 'A' and <= 'Z';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }
}
