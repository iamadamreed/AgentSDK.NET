using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.LiveProbes.Tests;

internal sealed class LocalProcessCommandProbeRunner : ICommandProbeRunner
{
    private static readonly SessionId s_probeSessionId = new("toolchain-probe");
    private static readonly string[] s_unixSystemBinDirectories =
    [
        "/opt/homebrew/bin",
        "/usr/local/bin",
        "/usr/bin",
        "/bin",
    ];

    private readonly IProcessHost _processHost;
    private long _nextEpoch;

    public LocalProcessCommandProbeRunner(IProcessHost? processHost = null)
    {
        _processHost = processHost ?? new LocalProcessHost();
    }

    public Task<(int ExitCode, string Stdout)> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        CancellationToken ct = default)
        => RunInDirectoryAsync(executable, args, Path.GetTempPath(), ct);

    internal async Task<(int ExitCode, string Stdout)> RunInDirectoryAsync(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        AgentLaunchPlan plan = new()
        {
            ExecutablePath = executable,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            Environment = BuildProbeEnvironment(executable, workingDirectory),
        };

        ulong epoch = unchecked((ulong)Interlocked.Increment(ref _nextEpoch));
        ProcessLaunchRequest request = new(s_probeSessionId, epoch, plan);

        IProcessHandle handle = await _processHost.LaunchAsync(request, ct).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            StringBuilder stdoutBuilder = new();
            Task drainStdout = DrainStdoutAsync(handle, stdoutBuilder, ct);
            Task drainStderr = DrainStderrAsync(handle, ct);

            ProcessExitInfo exitInfo = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(drainStdout, drainStderr).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            return (exitInfo.ExitCode ?? -1, stdoutBuilder.ToString());
        }
    }

    private static async Task DrainStdoutAsync(
        IProcessHandle handle,
        StringBuilder stdoutBuilder,
        CancellationToken ct)
    {
        bool firstLine = true;
        await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine: 0, ct).ConfigureAwait(false))
        {
            if (!firstLine)
            {
                stdoutBuilder.Append('\n');
            }

            firstLine = false;
            stdoutBuilder.Append(Encoding.UTF8.GetString(line.Payload.Span));
        }
    }

    private static async Task DrainStderrAsync(IProcessHandle handle, CancellationToken ct)
    {
        await foreach (string _ in handle.ReadStderrAsync(ct).ConfigureAwait(false))
        {
            // Drain stderr concurrently to prevent pipe deadlock.
        }
    }

    private static Dictionary<string, string> BuildProbeEnvironment(string executable, string workingDirectory)
    {
        List<string> pathEntries = [];
        HashSet<string> seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        string? exeDir = Path.IsPathRooted(executable) ? Path.GetDirectoryName(executable) : null;
        AddUniquePath(exeDir, pathEntries, seen);

        string? currentPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            foreach (string entry in currentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddUniquePath(entry, pathEntries, seen);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            AddUniquePath(Environment.SystemDirectory, pathEntries, seen);
        }
        else
        {
            foreach (string dir in s_unixSystemBinDirectories)
            {
                AddUniquePath(dir, pathEntries, seen);
            }
        }

        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["PATH"] = string.Join(Path.PathSeparator, pathEntries),
            ["TMPDIR"] = workingDirectory,
            ["LANG"] = "en_US.UTF-8",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        };

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            env["DOTNET_ROOT"] = dotnetRoot;
        }

        return env;
    }

    private static void AddUniquePath(string? directory, List<string> entries, HashSet<string> seen)
    {
        if (!string.IsNullOrWhiteSpace(directory) && seen.Add(directory))
        {
            entries.Add(directory);
        }
    }
}
