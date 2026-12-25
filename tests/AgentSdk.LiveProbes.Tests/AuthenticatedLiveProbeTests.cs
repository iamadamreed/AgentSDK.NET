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

    [Test]
    public async Task Antigravity_Concurrent_FileIsolated_OAuth_Probe_Skips_Without_Two_Accounts()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(OptInEnvVar), "1", StringComparison.Ordinal))
        {
            Skip.Test($"Set {OptInEnvVar}=1 to run concurrent Antigravity file-isolated OAuth probe.");
            return;
        }

        string? fileA = Environment.GetEnvironmentVariable("AGENTSDK_LIVE_AGY_OAUTH_FILE_A");
        string? fileB = Environment.GetEnvironmentVariable("AGENTSDK_LIVE_AGY_OAUTH_FILE_B");
        if (string.IsNullOrWhiteSpace(fileA) || string.IsNullOrWhiteSpace(fileB) || !File.Exists(fileA) || !File.Exists(fileB))
        {
            Skip.Test("Set AGENTSDK_LIVE_AGY_OAUTH_FILE_A and AGENTSDK_LIVE_AGY_OAUTH_FILE_B to run with two distinct Google accounts.");
            return;
        }

        string scratch = Path.Combine(Path.GetTempPath(), $"agy-oauth-probe-{Guid.NewGuid():N}");
        try
        {
            string shimBin = Path.Combine(scratch, "bin");
            string logPath = Path.Combine(scratch, "security.log");
            Directory.CreateDirectory(shimBin);
            if (!OperatingSystem.IsWindows())
            {
                string shim = Path.Combine(shimBin, "security");
                await File.WriteAllTextAsync(shim, $"#!/bin/sh\necho \"$@\" >> '{logPath}'\nexit 99\n").ConfigureAwait(false);
                File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Task<(int ExitCode, string Output)> runA = RunAgyLoginStatusAsync(Path.Combine(scratch, "home-a"), fileA, shimBin);
            Task<(int ExitCode, string Output)> runB = RunAgyLoginStatusAsync(Path.Combine(scratch, "home-b"), fileB, shimBin);
            (int ExitCode, string Output)[] results = await Task.WhenAll(runA, runB).ConfigureAwait(false);

            await Assert.That(results[0].ExitCode).IsEqualTo(0);
            await Assert.That(results[1].ExitCode).IsEqualTo(0);
            await Assert.That(results[0].Output).IsNotEqualTo(results[1].Output);
            await Assert.That(File.Exists(logPath)).IsFalse();
        }
        finally
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAgyLoginStatusAsync(string homeDir, string tokenFile, string shimBin)
    {
        string targetDir = Path.Combine(homeDir, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(targetDir);
        File.Copy(tokenFile, Path.Combine(targetDir, "antigravity-oauth-token"), overwrite: true);

        ProcessStartInfo psi = new("agy")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("login");
        psi.ArgumentList.Add("--status");
        psi.Environment["HOME"] = homeDir;
        psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        string existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = string.Concat(shimBin, Path.PathSeparator, existingPath);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start agy login --status.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        return (process.ExitCode, stdout.Trim());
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
