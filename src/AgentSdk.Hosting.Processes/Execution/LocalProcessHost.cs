using System.Diagnostics;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using Microsoft.Extensions.Logging;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// In-process <see cref="IProcessHost"/> implementation that writes pre-launch files atomically,
/// delivers credentials via restricted <c>0600</c> files inside a <c>0700</c> <c>.secrets</c> directory,
/// and spawns processes with a completely clean environment.
/// </summary>
/// <remarks>
/// All redirected stdio streams use BOM-free UTF-8 so child JSON/NDJSON parsers never receive a leading U+FEFF.
/// On .NET 11+, <c>ProcessStartInfo.InheritedHandles</c> is cleared to prevent leaking host file descriptors.
/// Credential files are overwritten with zeros and deleted on launch failure, process exit, or handle disposal.
/// </remarks>
public sealed partial class LocalProcessHost : IProcessHost
{
    // Emit no UTF-8 BOM so redirected stdin/stdout/stderr never prepend U+FEFF to JSON/NDJSON frames.
    private static readonly Encoding s_utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LocalProcessHost>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalProcessHost"/> class.
    /// </summary>
    /// <param name="timeProvider">Optional clock used to timestamp stdout frames.</param>
    /// <param name="logger">Optional logger receiving non-sensitive lifecycle diagnostics.</param>
    public LocalProcessHost(TimeProvider? timeProvider = null, ILogger<LocalProcessHost>? logger = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default)
    {
        ValidateLaunchRequest(request);
        ct.ThrowIfCancellationRequested();

        AgentLaunchPlan plan = request.Plan;
        await WritePreLaunchFilesAsync(plan.PreLaunchFiles, ct).ConfigureAwait(false);

        List<string> secretFiles = [];
        string? secretsDirectory = null;

        try
        {
            ProcessStartInfo startInfo = BuildProcessStartInfo(plan);

            if (plan.Credentials.Count > 0)
            {
                secretsDirectory = await WriteCredentialsAsync(
                    plan,
                    startInfo,
                    secretFiles,
                    ct).ConfigureAwait(false);
            }

            if (_logger is not null)
            {
                LogLaunching(_logger, request.SessionId.Value, request.AgentEpoch, plan.ExecutablePath, plan.WorkingDirectory);
            }

            Process process = Process.Start(startInfo)!;
            return new LocalProcessHandle(process, _timeProvider, secretFiles, secretsDirectory);
        }
        catch
        {
            ZeroAndDeleteSecrets(secretFiles, secretsDirectory);
            throw;
        }
    }

    private static void ValidateLaunchRequest(ProcessLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Plan is null)
        {
            throw new ArgumentException("Launch plan must not be null.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Plan.ExecutablePath))
        {
            throw new ArgumentException("Launch plan ExecutablePath must not be empty.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Plan.WorkingDirectory))
        {
            throw new ArgumentException("Launch plan WorkingDirectory must not be empty.", nameof(request));
        }
    }

    private static ProcessStartInfo BuildProcessStartInfo(AgentLaunchPlan plan)
    {
        // Intentionally leave UseShellExecute unset (defaults to false) so NativeAOT trims shell-execution code.
#pragma warning disable MA0163
        ProcessStartInfo startInfo = new()
        {
            FileName = plan.ExecutablePath,
            WorkingDirectory = plan.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = s_utf8NoBom,
            StandardOutputEncoding = s_utf8NoBom,
            StandardErrorEncoding = s_utf8NoBom,
        };
#pragma warning restore MA0163

#if NET11_0_OR_GREATER
        // .NET 11+: prevent leaking arbitrary host file descriptors or pipes into the child process.
        startInfo.InheritedHandles = [];
#endif

        foreach (string arg in plan.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment.Clear();
        foreach (KeyValuePair<string, string> kvp in plan.Environment)
        {
            startInfo.Environment[kvp.Key] = kvp.Value;
        }

        return startInfo;
    }

    /// <inheritdoc />
    public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default)
    {
        return Task.FromResult<IProcessHandle?>(null);
    }

    internal static void ZeroAndDeleteSecrets(IReadOnlyList<string> secretFiles, string? secretsDirectory)
    {
        foreach (string path in secretFiles)
        {
            try
            {
                if (File.Exists(path))
                {
                    long length = new FileInfo(path).Length;
                    if (length > 0)
                    {
                        using FileStream stream = new(path, FileMode.Open, FileAccess.Write, FileShare.None);
                        byte[] zeros = new byte[(int)Math.Min(length, 4096)];
                        long remaining = length;
                        while (remaining > 0)
                        {
                            int toWrite = (int)Math.Min(remaining, zeros.Length);
                            stream.Write(zeros, 0, toWrite);
                            remaining -= toWrite;
                        }

                        stream.Flush(flushToDisk: true);
                    }

                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup; never throw during process exit or dispose.
            }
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

    private static async Task WritePreLaunchFilesAsync(
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> preLaunchFiles,
        CancellationToken ct)
    {
        if (preLaunchFiles.Count == 0)
        {
            return;
        }

        foreach (KeyValuePair<string, ReadOnlyMemory<byte>> entry in preLaunchFiles)
        {
            ct.ThrowIfCancellationRequested();

            string targetPath = Path.GetFullPath(entry.Key);
            string? parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(entry.Value, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }

                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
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

                throw;
            }
        }
    }

    private async Task<string> WriteCredentialsAsync(
        AgentLaunchPlan plan,
        ProcessStartInfo startInfo,
        List<string> secretFiles,
        CancellationToken ct)
    {
        string baseTempDir = plan.Environment.TryGetValue("TMPDIR", out string? envTempDir)
            && !string.IsNullOrWhiteSpace(envTempDir)
            ? envTempDir
            : Path.GetTempPath();

        string secretsRoot = Path.Combine(baseTempDir, ".secrets");
        string launchSecretsDir = Path.Combine(secretsRoot, Guid.NewGuid().ToString("N"));

        CreateRestrictedDirectory(secretsRoot);
        CreateRestrictedDirectory(launchSecretsDir);

        for (int i = 0; i < plan.Credentials.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            CredentialBinding binding = plan.Credentials[i];

            if (binding.Mode == CredentialDeliveryMode.FileDescriptor && _logger is not null)
            {
                LogCredentialFdFallback(_logger, binding.Name);
            }

            string safeName = SanitizeFileName(binding.Name);
            string secretPath = Path.Combine(launchSecretsDir, $"{i:D2}-{safeName}");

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

            FileStream stream = new(secretPath, options);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(binding.SecretBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(secretPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            secretFiles.Add(secretPath);
            startInfo.Environment[binding.TargetEnvVar] = secretPath;
        }

        return launchSecretsDir;
    }

    private static void CreateRestrictedDirectory(string directoryPath)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directoryPath);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(directoryPath, mode);
        File.SetUnixFileMode(directoryPath, mode);
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "secret";
        }

        StringBuilder builder = new(name.Length);
        foreach (char ch in name)
        {
            bool safe = ch is '-' or '_' or '.'
                || ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'z'
                || ch is >= 'A' and <= 'Z';
            builder.Append(safe ? ch : '_');
        }

        return builder.ToString();
    }

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Debug,
        Message = "Launching process for session {SessionId} epoch {AgentEpoch}: {ExecutablePath} in {WorkingDirectory}.")]
    private static partial void LogLaunching(
        ILogger logger,
        string sessionId,
        ulong agentEpoch,
        string executablePath,
        string workingDirectory);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Debug,
        Message = "Credential binding '{CredentialName}' requested FileDescriptor mode; falling back to RestrictedFile delivery.")]
    private static partial void LogCredentialFdFallback(
        ILogger logger,
        string credentialName);
}
