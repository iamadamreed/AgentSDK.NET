using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.Hosting.Processes.Git;

/// <summary>
/// Executes host-side <c>git</c> operations safely through an <see cref="IProcessHost"/>,
/// disabling hooks, fsmonitor, symlinks, external diff/pager/credential helpers, and unsafe protocols,
/// and cloning isolated workspaces with <c>--no-local</c>.
/// </summary>
/// <remarks>
/// Safety invariants: every invocation prepends hardened untrusted-repository <c>-c</c> flags,
/// passes <c>--no-local</c> and a <c>--</c> option terminator on clones to prevent hard-link sharing
/// and flag injection, rejects symlink destination/mirror directories, disables interactive prompts
/// (<c>GIT_TERMINAL_PROMPT=0</c>) and host/global config files with a minimal <c>PATH</c>, scrubs
/// secrets from exception stderr payloads, and drains stdout/stderr concurrently so pipe buffers
/// cannot deadlock before exit.
/// </remarks>
public sealed class SafeGitWorkspaceCloner
{
    private static readonly SessionId s_gitSessionId = new("git-host");
    private static readonly string[] s_unixSystemBinDirectories =
    [
        "/usr/local/bin",
        "/usr/bin",
        "/bin",
    ];

    private static readonly string[] s_hardenedGitConfigArgs =
    [
        "-c", "core.hooksPath=/dev/null",
        "-c", "core.fsmonitor=false",
        "-c", "core.symlinks=false",
        "-c", "safe.bareRepository=explicit",
        "-c", "protocol.file.allow=never",
        "-c", "protocol.ext.allow=never",
        "-c", "diff.external=",
        "-c", "core.pager=cat",
        "-c", "credential.helper=",
        "-c", "gc.auto=0",
    ];

    private readonly IProcessHost _processHost;
    private readonly string _gitExecutablePath;
    private long _nextEpoch;

    /// <summary>
    /// Initializes a new instance of the <see cref="SafeGitWorkspaceCloner"/> class.
    /// </summary>
    /// <param name="processHost">The process host used to execute all <c>git</c> commands.</param>
    /// <param name="gitExecutablePath">The <c>git</c> executable name or absolute path.</param>
    public SafeGitWorkspaceCloner(IProcessHost processHost, string gitExecutablePath = "git")
    {
        ArgumentNullException.ThrowIfNull(processHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(gitExecutablePath);

        _processHost = processHost;
        _gitExecutablePath = gitExecutablePath;
    }

    /// <summary>
    /// Clones an isolated repository workspace using <c>git clone --no-local</c>,
    /// optionally leveraging a read-only reference mirror and checking out a specific branch.
    /// </summary>
    /// <param name="sourceRepository">The source repository URL or filesystem path.</param>
    /// <param name="destinationDirectory">The target directory for the cloned workspace.</param>
    /// <param name="referenceMirrorDirectory">Optional read-only local mirror passed via <c>--reference-if-able</c>.</param>
    /// <param name="branch">Optional branch or tag name passed via <c>--branch</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The completed process exit information.</returns>
    /// <exception cref="AgentProcessException">Thrown when <c>git clone</c> exits with a non-zero exit code.</exception>
    public async Task<ProcessExitInfo> CloneIsolatedWorkspaceAsync(
        string sourceRepository,
        string destinationDirectory,
        string? referenceMirrorDirectory = null,
        string? branch = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRepository);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        ThrowIfSymlinkOrReparsePoint(destinationDirectory, nameof(destinationDirectory));
        if (!string.IsNullOrWhiteSpace(referenceMirrorDirectory))
        {
            ThrowIfSymlinkOrReparsePoint(referenceMirrorDirectory, nameof(referenceMirrorDirectory));
        }

        bool allowLocalFileProtocol = IsVerifiedLocalDirectory(sourceRepository);
        List<string> args = ["clone", "--no-local"];

        if (!string.IsNullOrWhiteSpace(referenceMirrorDirectory))
        {
            args.Add("--reference-if-able");
            args.Add(referenceMirrorDirectory);
        }

        if (!string.IsNullOrWhiteSpace(branch))
        {
            args.Add("--branch");
            args.Add(branch);
        }

        args.Add("--");
        args.Add(sourceRepository);
        args.Add(destinationDirectory);

        string workingDirectory = ResolveCloneWorkingDirectory(destinationDirectory);
        ProcessExitInfo exit = await RunSafeGitCommandCoreAsync(
            workingDirectory,
            args,
            allowLocalFileProtocol,
            ct).ConfigureAwait(false);

        if (exit.ExitCode != 0)
        {
            string redactedStderr = SecretRedactor.Redact(exit.StderrTail);
            throw new AgentProcessException(
                exit.ExitCode,
                redactedStderr,
                exit.Reason,
                $"Safe git clone failed with exit code {exit.ExitCode}: {redactedStderr}");
        }

        return exit;
    }

    /// <summary>
    /// Creates a full or incremental Git bundle at <paramref name="bundleOutputPath"/> using hardened flags
    /// while keeping <c>protocol.file.allow=never</c>.
    /// </summary>
    /// <param name="repositoryDirectory">Source Git repository working directory.</param>
    /// <param name="bundleOutputPath">Destination bundle file path.</param>
    /// <param name="baseCommitSha">Optional base commit SHA for an incremental <c>&lt;base&gt;..&lt;target&gt;</c> bundle.</param>
    /// <param name="targetRef">Target revision expression (defaults to <c>"HEAD"</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The completed process exit information.</returns>
    /// <exception cref="AgentProcessException">Thrown when <c>git bundle create</c> exits non-zero.</exception>
    public async Task<ProcessExitInfo> CreateIncrementalBundleAsync(
        string repositoryDirectory,
        string bundleOutputPath,
        string? baseCommitSha = null,
        string targetRef = "HEAD",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleOutputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetRef);

        ThrowIfSymlinkOrReparsePoint(repositoryDirectory, nameof(repositoryDirectory));
        ThrowIfSymlinkOrReparsePoint(bundleOutputPath, nameof(bundleOutputPath));
        RejectLeadingDash(targetRef, nameof(targetRef));

        string fullOutputPath = Path.GetFullPath(bundleOutputPath);
        string? parentDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string revisionRange = targetRef.Trim();
        if (!string.IsNullOrWhiteSpace(baseCommitSha))
        {
            string trimmedBase = baseCommitSha.Trim();
            RejectLeadingDash(trimmedBase, nameof(baseCommitSha));
            revisionRange = $"{trimmedBase}..{revisionRange}";
        }

        string[] args = ["bundle", "create", fullOutputPath, revisionRange];
        ProcessExitInfo exit = await RunSafeGitCommandCoreAsync(
            repositoryDirectory,
            args,
            allowLocalFileProtocol: false,
            ct).ConfigureAwait(false);
        ThrowIfNonZero(exit, "Safe git bundle create failed");
        return exit;
    }

    /// <summary>
    /// Verifies and unbundles a Git bundle into <paramref name="targetRepositoryDirectory"/> using
    /// <c>git bundle verify</c> followed by <c>git bundle unbundle</c> with <c>protocol.file.allow=never</c>.
    /// </summary>
    /// <param name="targetRepositoryDirectory">Destination Git repository working directory.</param>
    /// <param name="bundlePath">Path to the bundle file to verify and unbundle.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The completed <c>git bundle unbundle</c> exit information.</returns>
    /// <exception cref="AgentProcessException">Thrown when verification or unbundling exits non-zero.</exception>
    public async Task<ProcessExitInfo> ApplyVerifiedBundleAsync(
        string targetRepositoryDirectory,
        string bundlePath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetRepositoryDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundlePath);

        ThrowIfSymlinkOrReparsePoint(targetRepositoryDirectory, nameof(targetRepositoryDirectory));
        ThrowIfSymlinkOrReparsePoint(bundlePath, nameof(bundlePath));

        string fullBundlePath = Path.GetFullPath(bundlePath);
        ProcessExitInfo verifyExit = await RunSafeGitCommandCoreAsync(
            targetRepositoryDirectory,
            ["bundle", "verify", fullBundlePath],
            allowLocalFileProtocol: false,
            ct).ConfigureAwait(false);
        ThrowIfNonZero(verifyExit, "Safe git bundle verify failed");

        ProcessExitInfo unbundleExit = await RunSafeGitCommandCoreAsync(
            targetRepositoryDirectory,
            ["bundle", "unbundle", fullBundlePath],
            allowLocalFileProtocol: false,
            ct).ConfigureAwait(false);
        ThrowIfNonZero(unbundleExit, "Safe git bundle unbundle failed");
        return unbundleExit;
    }

    /// <summary>
    /// Executes a hardened <c>git</c> command with <c>protocol.file.allow=never</c> and captures stdout lines.
    /// </summary>
    /// <param name="workingDirectory">Working directory for the command.</param>
    /// <param name="arguments">Git arguments appended after mandatory safety configuration flags.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The exit info and captured stdout lines.</returns>
    public async Task<(ProcessExitInfo ExitInfo, IReadOnlyList<string> StdoutLines)> RunSafeGitCommandCaptureLinesAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);

        List<string> safeArguments = BuildSafeArguments(arguments, allowLocalFileProtocol: false);
        AgentLaunchPlan plan = new()
        {
            ExecutablePath = _gitExecutablePath,
            Arguments = safeArguments,
            WorkingDirectory = workingDirectory,
            Environment = BuildGitEnvironment(_gitExecutablePath, allowLocalFileProtocol: false),
        };

        ulong epoch = unchecked((ulong)Interlocked.Increment(ref _nextEpoch));
        ProcessLaunchRequest request = new(s_gitSessionId, epoch, plan);

        List<string> capturedLines = [];
        IProcessHandle handle = await _processHost.LaunchAsync(request, ct).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            Task drainStdout = CaptureStdoutAsync(handle, capturedLines, ct);
            Task drainStderr = DrainStderrAsync(handle, ct);

            ProcessExitInfo exitInfo = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(drainStdout, drainStderr).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            return (exitInfo, capturedLines);
        }
    }

    /// <summary>
    /// Executes a <c>git</c> command with untrusted-repository safety configuration flags unconditionally applied.
    /// </summary>
    /// <param name="workingDirectory">Working directory for the command.</param>
    /// <param name="arguments">Git arguments appended after the mandatory safety configuration flags.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The classified exit info reported by the process host.</returns>
    public Task<ProcessExitInfo> RunSafeGitCommandAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct = default)
    {
        return RunSafeGitCommandCoreAsync(
            workingDirectory,
            arguments,
            allowLocalFileProtocol: false,
            ct);
    }

    private async Task<ProcessExitInfo> RunSafeGitCommandCoreAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        bool allowLocalFileProtocol,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);

        List<string> safeArguments = BuildSafeArguments(arguments, allowLocalFileProtocol);

        AgentLaunchPlan plan = new()
        {
            ExecutablePath = _gitExecutablePath,
            Arguments = safeArguments,
            WorkingDirectory = workingDirectory,
            Environment = BuildGitEnvironment(_gitExecutablePath, allowLocalFileProtocol),
        };

        ulong epoch = unchecked((ulong)Interlocked.Increment(ref _nextEpoch));
        ProcessLaunchRequest request = new(s_gitSessionId, epoch, plan);

        IProcessHandle handle = await _processHost.LaunchAsync(request, ct).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            Task drainStdout = DrainStdoutAsync(handle, ct);
            Task drainStderr = DrainStderrAsync(handle, ct);

            ProcessExitInfo exitInfo = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(drainStdout, drainStderr).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            return exitInfo;
        }
    }

    private static List<string> BuildSafeArguments(IReadOnlyList<string> arguments, bool allowLocalFileProtocol)
    {
        List<string> safeArguments = new(arguments.Count + s_hardenedGitConfigArgs.Length + 3);
        safeArguments.AddRange(s_hardenedGitConfigArgs);

        if (allowLocalFileProtocol)
        {
            safeArguments.Add("-c");
            safeArguments.Add("protocol.file.allow=always");
        }

        int subcommandIndex = FindSubcommandIndex(arguments);
        bool isDiff = subcommandIndex >= 0
            && string.Equals(arguments[subcommandIndex], "diff", StringComparison.Ordinal);
        bool hasNoExtDiff = isDiff && ContainsNoExtDiff(arguments, subcommandIndex + 1);

        for (int i = 0; i < arguments.Count; i++)
        {
            safeArguments.Add(arguments[i]);
            if (isDiff && !hasNoExtDiff && i == subcommandIndex)
            {
                safeArguments.Add("--no-ext-diff");
            }
        }

        return safeArguments;
    }

    private static int FindSubcommandIndex(IReadOnlyList<string> arguments)
    {
        for (int i = 0; i < arguments.Count; i++)
        {
            string arg = arguments[i];
            if (string.Equals(arg, "--", StringComparison.Ordinal))
            {
                return -1;
            }

            if (string.Equals(arg, "-c", StringComparison.Ordinal)
                || string.Equals(arg, "-C", StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            if (!arg.StartsWith('-'))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool ContainsNoExtDiff(IReadOnlyList<string> arguments, int startIndex)
    {
        for (int i = startIndex; i < arguments.Count; i++)
        {
            if (string.Equals(arguments[i], "--", StringComparison.Ordinal))
            {
                return false;
            }

            if (string.Equals(arguments[i], "--no-ext-diff", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void ThrowIfSymlinkOrReparsePoint(string path, string paramName)
    {
        try
        {
            FileInfo fileInfo = new(path);
            if (fileInfo.LinkTarget is not null
                || (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new ArgumentException($"Path '{path}' cannot be a symlink or reparse point.", paramName);
            }

            DirectoryInfo dirInfo = new(path);
            if (dirInfo.LinkTarget is not null
                || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new ArgumentException($"Path '{path}' cannot be a symlink or reparse point.", paramName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"Unable to inspect path '{path}': {ex.Message}", paramName, ex);
        }
    }

    private static bool IsVerifiedLocalDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            DirectoryInfo info = new(path);
            return info.LinkTarget is null && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static async Task CaptureStdoutAsync(IProcessHandle handle, List<string> lines, CancellationToken ct)
    {
        await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine: 0, ct).ConfigureAwait(false))
        {
            lines.Add(System.Text.Encoding.UTF8.GetString(line.Payload.Span));
        }
    }

    private static void RejectLeadingDash(string value, string paramName)
    {
        if (value.TrimStart().StartsWith('-'))
        {
            throw new ArgumentException($"Argument '{value}' cannot start with '-'.", paramName);
        }
    }

    private static void ThrowIfNonZero(ProcessExitInfo exit, string prefix)
    {
        if (exit.ExitCode == 0)
        {
            return;
        }

        string redactedStderr = SecretRedactor.Redact(exit.StderrTail);
        throw new AgentProcessException(
            exit.ExitCode,
            redactedStderr,
            exit.Reason,
            $"{prefix} with exit code {exit.ExitCode}: {redactedStderr}");
    }

    private static async Task DrainStdoutAsync(IProcessHandle handle, CancellationToken ct)
    {
        await foreach (TimestampedLine _ in handle.ReadLinesAsync(afterLine: 0, ct).ConfigureAwait(false))
        {
            // Drain stdout concurrently to prevent pipe deadlock.
        }
    }

    private static async Task DrainStderrAsync(IProcessHandle handle, CancellationToken ct)
    {
        await foreach (string _ in handle.ReadStderrAsync(ct).ConfigureAwait(false))
        {
            // Drain stderr concurrently to prevent pipe deadlock.
        }
    }

    private static Dictionary<string, string> BuildGitEnvironment(
        string gitExecutablePath,
        bool allowLocalFileProtocol)
    {
        List<string> pathEntries = [];
        string? exeDir = Path.IsPathRooted(gitExecutablePath) ? Path.GetDirectoryName(gitExecutablePath) : null;
        if (!string.IsNullOrWhiteSpace(exeDir))
        {
            pathEntries.Add(exeDir);
        }

        if (OperatingSystem.IsWindows())
        {
            if (!string.IsNullOrWhiteSpace(Environment.SystemDirectory))
            {
                pathEntries.Add(Environment.SystemDirectory);
            }
        }
        else
        {
            pathEntries.AddRange(s_unixSystemBinDirectories);
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = "/dev/null",
            ["GIT_NO_REPLACE_OBJECTS"] = "1",
            ["GIT_ALLOW_PROTOCOL"] = allowLocalFileProtocol ? "https:ssh:file" : "https:ssh",
            ["LANG"] = "en_US.UTF-8",
            ["PATH"] = string.Join(Path.PathSeparator, pathEntries),
        };
    }

    private static string ResolveCloneWorkingDirectory(string destinationDirectory)
    {
        try
        {
            string fullDestination = Path.GetFullPath(destinationDirectory);
            string? parent = Path.GetDirectoryName(fullDestination);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                return parent;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Fall through to temp directory.
        }

        return Path.GetTempPath();
    }
}
