using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution.Native;
using AgentSdk.Hosting.Processes.Sandbox;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// In-process <see cref="IProcessHost"/> implementation that enforces optional host admission control,
/// writes pre-launch files atomically, delivers credentials via Unix anonymous pipes (.NET 11+) or
/// restricted files protected by POSIX <c>0600</c>/<c>0700</c> modes or owner-only NTFS ACLs,
/// and spawns processes with a completely clean environment.
/// </summary>
/// <remarks>
/// All redirected stdio streams use BOM-free UTF-8 so child JSON/NDJSON parsers never receive a leading U+FEFF.
/// On .NET 11+, <c>ProcessStartInfo.InheritedHandles</c> is restricted and <c>KillOnParentExit</c> is enabled
/// on Linux and Windows (never macOS). Credential files are overwritten with zeros and deleted on launch failure,
/// process exit, or handle disposal.
/// </remarks>
public sealed partial class LocalProcessHost : IProcessHost
{
    private const int MaxPipeCredentialBytes = 16 * 1024;

    // Emit no UTF-8 BOM so redirected stdin/stdout/stderr never prepend U+FEFF to JSON/NDJSON frames.
    private static readonly Encoding s_utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LocalProcessHost>? _logger;
    private readonly IHostAdmissionController? _admissionController;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalProcessHost"/> class.
    /// </summary>
    /// <param name="timeProvider">Optional clock used to timestamp stdout frames and exit info.</param>
    /// <param name="logger">Optional logger receiving non-sensitive lifecycle diagnostics.</param>
    /// <param name="admissionController">Optional admission controller guarding host concurrency, memory, and disk headroom.</param>
    public LocalProcessHost(
        TimeProvider? timeProvider = null,
        ILogger<LocalProcessHost>? logger = null,
        IHostAdmissionController? admissionController = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _admissionController = admissionController;
    }

    /// <inheritdoc />
    public async Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default)
    {
        ValidateLaunchRequest(request);
        ct.ThrowIfCancellationRequested();

        AgentLaunchPlan plan = request.Plan;
        ProcessContainmentPolicy policy = plan.Containment ?? new ProcessContainmentPolicy();
        string baseTempDir = ResolveBaseTempDirectory(plan);

        bool slotAcquired = await TryAcquireAdmissionSlotAsync(plan.WorkingDirectory, baseTempDir, ct)
            .ConfigureAwait(false);

        try
        {
            return await LaunchAdmittedAsync(request, policy, baseTempDir, slotAcquired, ct)
                .ConfigureAwait(false);
        }
        catch
        {
            if (slotAcquired)
            {
                _admissionController?.ReleaseProcessSlot();
            }

            throw;
        }
    }

    private async Task<IProcessHandle> LaunchAdmittedAsync(
        ProcessLaunchRequest request,
        ProcessContainmentPolicy policy,
        string baseTempDir,
        bool slotAcquired,
        CancellationToken ct)
    {
        AgentLaunchPlan plan = request.Plan;
        List<string> secretFiles = [];
        List<SafeFileHandle> inheritedReadEnds = [];
        string? secretsDirectory = null;
        Win32JobObject? jobObject = null;

        try
        {
            await WritePreLaunchFilesAsync(plan.PreLaunchFiles, ct).ConfigureAwait(false);
            ProcessStartInfo startInfo = BuildProcessStartInfo(plan, policy);

            if (plan.Credentials.Count > 0)
            {
                secretsDirectory = await WriteCredentialsAsync(
                    plan, baseTempDir, startInfo, secretFiles, inheritedReadEnds, ct).ConfigureAwait(false);
            }

            jobObject = OperatingSystem.IsWindows() && policy.IsolateProcessGroup
                ? Win32JobObject.TryCreate(policy)
                : null;

            if (_logger is not null)
            {
                LogLaunching(_logger, request.SessionId.Value, request.AgentEpoch, plan.ExecutablePath, plan.WorkingDirectory);
            }

            Process process = StartProcessAndReleaseParentHandles(startInfo, inheritedReadEnds);
            ApplyPostStartContainment(process, policy, jobObject);
            AgentSdkDiagnostics.ProcessLaunches.Add(
                1,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProcessHostKindTag, "local"));

            return new LocalProcessHandle(
                process, _timeProvider, secretFiles, secretsDirectory, policy, jobObject,
                slotAcquired ? _admissionController : null, _timeProvider.GetUtcNow());
        }
        catch
        {
            DisposeHandles(inheritedReadEnds);
            jobObject?.Dispose();
            ZeroAndDeleteSecrets(secretFiles, secretsDirectory);
            throw;
        }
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

    private async Task<bool> TryAcquireAdmissionSlotAsync(
        string workingDirectory,
        string baseTempDir,
        CancellationToken ct)
    {
        if (_admissionController is null)
        {
            return false;
        }

        AdmissionDecision decision = await _admissionController
            .TryAdmitProcessAsync(workingDirectory, baseTempDir, ct)
            .ConfigureAwait(false);

        if (!decision.Admitted)
        {
            string reason = decision.RejectionReason ?? "Host admission rejected.";
            throw new HostAdmissionRejectedException(
                reason,
                decision.RetryAfter,
                $"Process launch rejected by host admission controller: {reason}");
        }

        return true;
    }

    private static Process StartProcessAndReleaseParentHandles(
        ProcessStartInfo startInfo,
        List<SafeFileHandle> inheritedReadEnds)
    {
        try
        {
            return Process.Start(startInfo)!;
        }
        finally
        {
            DisposeHandles(inheritedReadEnds);
        }
    }

    private static void ApplyPostStartContainment(
        Process process,
        ProcessContainmentPolicy policy,
        Win32JobObject? jobObject)
    {
        if (OperatingSystem.IsWindows() && jobObject is not null)
        {
            _ = jobObject.TryAssignProcess(process);
        }

        if (OperatingSystem.IsLinux())
        {
            LinuxContainment.TryApplyResourceLimits(process.Id, policy.Limits);
        }
    }

    private static void DisposeHandles(List<SafeFileHandle> handles)
    {
        foreach (SafeFileHandle handle in handles)
        {
            handle.Dispose();
        }

        handles.Clear();
    }

    private static void ZeroAndDeleteFile(string path)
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; never throw during process exit or dispose.
        }
    }

    private static string ResolveBaseTempDirectory(AgentLaunchPlan plan)
    {
        return plan.Environment.TryGetValue("TMPDIR", out string? envTempDir)
            && !string.IsNullOrWhiteSpace(envTempDir)
            ? envTempDir
            : Path.GetTempPath();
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

        if (Path.IsPathRooted(request.Plan.WorkingDirectory))
        {
            _ = CanonicalPathValidator.ValidateDirectory(
                request.Plan.WorkingDirectory,
                nameof(request.Plan.WorkingDirectory));
        }
    }

    private static ProcessStartInfo BuildProcessStartInfo(AgentLaunchPlan plan, ProcessContainmentPolicy policy)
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

        // KillOnParentExit is supported only on Linux and Windows (never macOS).
        if (policy.KillOnParentExit && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
        {
            startInfo.KillOnParentExit = true;
        }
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
                FileStreamOptions streamOptions = new()
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 4096,
                    Options = FileOptions.Asynchronous,
                };
                if (!OperatingSystem.IsWindows())
                {
                    streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                FileStream stream = new(tempPath, streamOptions);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(entry.Value, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }

                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                DeleteTempFileQuietly(tempPath);
                throw;
            }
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

    private async Task<string?> WriteCredentialsAsync(
        AgentLaunchPlan plan,
        string baseTempDir,
        ProcessStartInfo startInfo,
        List<string> secretFiles,
        List<SafeFileHandle> inheritedReadEnds,
        CancellationToken ct)
    {
        string? launchSecretsDir = null;

        for (int i = 0; i < plan.Credentials.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            CredentialBinding binding = plan.Credentials[i];

            if (binding.Mode == CredentialDeliveryMode.EnvironmentValue)
            {
                startInfo.Environment[binding.TargetEnvVar] = Encoding.UTF8.GetString(binding.SecretBytes.Span);
                continue;
            }

            if (TryStageCredentialPipe(binding, startInfo, inheritedReadEnds))
            {
                continue;
            }

            if (binding.Mode == CredentialDeliveryMode.FileDescriptor)
            {
                if (binding.TargetEnvVar.EndsWith("_FILE_DESCRIPTOR", StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(binding.FallbackValueEnvVar))
                    {
                        if (_logger is not null)
                        {
                            LogCredentialFdFallback(_logger, binding.Name);
                        }

                        startInfo.Environment[binding.FallbackValueEnvVar] = Encoding.UTF8.GetString(binding.SecretBytes.Span);
                        continue;
                    }

                    throw new AgentStartupException(
                        $"Credential '{binding.Name}' requires file-descriptor delivery for '{binding.TargetEnvVar}', which is unavailable on this platform and no FallbackValueEnvVar was supplied.");
                }

                if (_logger is not null)
                {
                    LogCredentialFdFallback(_logger, binding.Name);
                }
            }

            launchSecretsDir ??= EnsureLaunchSecretsDirectory(baseTempDir);
            string secretPath = await WriteSecretFileAsync(launchSecretsDir, i, binding, ct).ConfigureAwait(false);
            secretFiles.Add(secretPath);
            startInfo.Environment[binding.TargetEnvVar] = secretPath;
        }

        return launchSecretsDir;
    }

    private static bool TryStageCredentialPipe(
        CredentialBinding binding,
        ProcessStartInfo startInfo,
        List<SafeFileHandle> inheritedReadEnds)
    {
#if NET11_0_OR_GREATER
        if (binding.Mode != CredentialDeliveryMode.FileDescriptor
            || OperatingSystem.IsWindows()
            || binding.SecretBytes.Length > MaxPipeCredentialBytes)
        {
            return false;
        }

        SafeFileHandle.CreateAnonymousPipe(out SafeFileHandle readEnd, out SafeFileHandle writeEnd);
        try
        {
            using (FileStream pipeWriter = new(writeEnd, FileAccess.Write))
            {
                pipeWriter.Write(binding.SecretBytes.Span);
                pipeWriter.Flush();
            }

            startInfo.InheritedHandles ??= [];
            startInfo.InheritedHandles.Add(readEnd);
            inheritedReadEnds.Add(readEnd);

            string fdText = ((int)readEnd.DangerousGetHandle()).ToString(CultureInfo.InvariantCulture);
            startInfo.Environment[binding.TargetEnvVar] = binding.TargetEnvVar.EndsWith("_FILE_DESCRIPTOR", StringComparison.Ordinal)
                ? fdText
                : string.Concat("/dev/fd/", fdText);
            return true;
        }
        catch
        {
            if (!inheritedReadEnds.Contains(readEnd))
            {
                readEnd.Dispose();
            }

            throw;
        }
#else
        return false;
#endif
    }

    private static string EnsureLaunchSecretsDirectory(string baseTempDir)
    {
        string secretsRoot = Path.Combine(baseTempDir, ".secrets");
        string launchSecretsDir = Path.Combine(secretsRoot, Guid.NewGuid().ToString("N"));

        CreateRestrictedDirectory(secretsRoot);
        CreateRestrictedDirectory(launchSecretsDir);
        return launchSecretsDir;
    }

    private static async Task<string> WriteSecretFileAsync(
        string launchSecretsDir,
        int index,
        CredentialBinding binding,
        CancellationToken ct)
    {
        string safeName = SanitizeFileName(binding.Name);
        string secretPath = Path.Combine(launchSecretsDir, $"{index:D2}-{safeName}");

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

        if (OperatingSystem.IsWindows())
        {
            WindowsSecretAcl.ApplyFileAcl(secretPath);
        }
        else
        {
            File.SetUnixFileMode(secretPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return secretPath;
    }

    private static void CreateRestrictedDirectory(string directoryPath)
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
        Message = "Credential binding '{CredentialName}' requested FileDescriptor mode; falling back to alternate delivery.")]
    private static partial void LogCredentialFdFallback(
        ILogger logger,
        string credentialName);
}
