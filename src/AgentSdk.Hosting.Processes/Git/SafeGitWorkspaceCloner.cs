using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Git;

/// <summary>
/// Executes host-side <c>git</c> operations safely through an <see cref="IProcessHost"/>,
/// disabling hooks and filesystem monitors and cloning isolated workspaces with <c>--no-local</c>.
/// </summary>
/// <remarks>
/// Safety invariants: every invocation prepends <c>-c core.hooksPath=/dev/null -c core.fsmonitor=false</c> to block
/// repository-controlled code execution, passes <c>--no-local</c> and a <c>--</c> option terminator on clones to prevent
/// hard-link sharing and flag injection, disables interactive prompts (<c>GIT_TERMINAL_PROMPT=0</c>) with a minimal
/// <c>PATH</c>, and drains stdout/stderr concurrently so pipe buffers cannot deadlock before exit.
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
        ProcessExitInfo exit = await RunSafeGitCommandAsync(workingDirectory, args, ct).ConfigureAwait(false);

        if (exit.ExitCode != 0)
        {
            throw new AgentProcessException(
                exit.ExitCode,
                exit.StderrTail,
                exit.Reason,
                $"Safe git clone failed with exit code {exit.ExitCode}: {exit.StderrTail}");
        }

        return exit;
    }

    /// <summary>
    /// Executes a <c>git</c> command with agent-controlled hooks and fsmonitor unconditionally disabled.
    /// </summary>
    /// <param name="workingDirectory">Working directory for the command.</param>
    /// <param name="arguments">Git arguments appended after the mandatory safety configuration flags.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The classified exit info reported by the process host.</returns>
    public async Task<ProcessExitInfo> RunSafeGitCommandAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);

        List<string> safeArguments = new(arguments.Count + 4)
        {
            "-c",
            "core.hooksPath=/dev/null",
            "-c",
            "core.fsmonitor=false",
        };

        foreach (string arg in arguments)
        {
            safeArguments.Add(arg);
        }

        AgentLaunchPlan plan = new()
        {
            ExecutablePath = _gitExecutablePath,
            Arguments = safeArguments,
            WorkingDirectory = workingDirectory,
            Environment = BuildGitEnvironment(_gitExecutablePath),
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

    private static Dictionary<string, string> BuildGitEnvironment(string gitExecutablePath)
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
