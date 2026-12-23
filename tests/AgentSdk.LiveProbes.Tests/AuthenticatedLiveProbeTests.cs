using System.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.LiveProbes.Tests;

/// <summary>
/// Opt-in live authenticated Milestone 0 probe runner (skipped by default in CI).
/// Set <c>AGENTSDK_RUN_LIVE_AUTH_PROBES=1</c> on a developer host with active CLI auth to execute.
/// </summary>
[NotInParallel("LocalProcessHost")]
public sealed class AuthenticatedLiveProbeTests
{
    private const string OptInEnvVar = "AGENTSDK_RUN_LIVE_AUTH_PROBES";

    [Test]
    [Arguments("p01")]
    [Arguments("p03")]
    [Arguments("p04")]
    [Arguments("p05")]
    public async Task Live_Milestone0_Probe_Script_Succeeds_When_Opted_In(string probeId)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(OptInEnvVar), "1", StringComparison.Ordinal))
        {
            Skip.Test($"Set {OptInEnvVar}=1 to run live authenticated Milestone 0 probe '{probeId}'.");
            return;
        }

        string repoRoot = LocateRepositoryRoot();
        string scriptPath = Path.Combine(repoRoot, "eng", "probes", "run-milestone0-live-probes.py");

        string pythonExecutable = OperatingSystem.IsWindows() ? "python" : "python3";
        ProcessStartInfo psi = new(pythonExecutable)
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--probe");
        psi.ArgumentList.Add(probeId);

        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start python3 for probe '{probeId}'.");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        await Assert.That(process.ExitCode).IsEqualTo(0);
        await Assert.That(stderr).IsEmpty();
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AgentSDK.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing AgentSDK.slnx.");
    }
}
