using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.LiveProbes.Tests;

[NotInParallel("LocalProcessHost")]
public sealed class ScratchCliHandshakeTests
{
    [Test]
    public Task Claude_Scratch_Unauthenticated_Handshake_Is_Isolated()
        => VerifyScratchHandshakeAsync(new ClaudeHarnessDriver());

    [Test]
    public Task Antigravity_Scratch_Unauthenticated_Handshake_Is_Isolated()
        => VerifyScratchHandshakeAsync(new AntigravityHarnessDriver());

    [Test]
    public Task Grok_Scratch_Unauthenticated_Handshake_Is_Isolated()
        => VerifyScratchHandshakeAsync(new GrokHarnessDriver());

    private static async Task VerifyScratchHandshakeAsync(IHarnessDriver driver)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(20));
        string scratchRoot = Path.Combine(
            Path.GetTempPath(),
            string.Concat("agentsdk-scratch-handshake-", Guid.NewGuid().ToString("N")));

        string repoDir = Path.Combine(scratchRoot, "repo");
        string configDir = Path.Combine(scratchRoot, "config");
        string tempDir = Path.Combine(scratchRoot, "tmp");

        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(tempDir);

        try
        {
            HarnessStartSpec spec = new()
            {
                SessionId = new SessionId("scratch-handshake"),
                AgentEpoch = 1,
                VendorSessionId = Guid.NewGuid().ToString("D"),
                Mode = StartMode.New,
                WorkingDirectory = repoDir,
                ConfigDirectory = configDir,
                TempDirectory = tempDir,
                SystemPromptSnapshot = "Scratch unauthenticated handshake check.",
            };

            AgentLaunchPlan? plan = TryPlanLaunch(driver, spec);
            if (plan is null)
            {
                return;
            }

            await Assert.That(plan.Credentials.Count).IsEqualTo(0);
            await AssertEnvironmentStrictlyIsolatedAsync(plan.Environment, driver.ProviderId, configDir, tempDir)
                .ConfigureAwait(false);
            EnsureIsolatedDirectoriesExist(plan.Environment);

            await ExecuteIsolatedHandshakeAsync(driver, spec, plan, cts.Token).ConfigureAwait(false);

            string[] repoEntries = Directory.GetFileSystemEntries(repoDir);
            await Assert.That(repoEntries.Length).IsEqualTo(0);
        }
        finally
        {
            TryDeleteDirectory(scratchRoot);
        }
    }

    private static AgentLaunchPlan? TryPlanLaunch(IHarnessDriver driver, HarnessStartSpec spec)
    {
        try
        {
            return driver.PlanLaunch(spec);
        }
        catch (CliNotFoundException ex)
        {
            Skip.Test($"CLI binary for provider '{ex.Provider}' not installed ('{ex.ExecutablePath}').");
            return null;
        }
    }

    private static async Task ExecuteIsolatedHandshakeAsync(
        IHarnessDriver driver,
        HarnessStartSpec spec,
        AgentLaunchPlan plan,
        CancellationToken ct)
    {
        LocalProcessHost processHost = new();
        ProcessLaunchRequest request = new(spec.SessionId, spec.AgentEpoch, plan);
        IProcessHandle handle = await processHost.LaunchAsync(request, ct).ConfigureAwait(false);

        await using (handle.ConfigureAwait(false))
        {
            ILineWriter lineWriter = (ILineWriter)handle;
            Task drainStdout = DrainStdoutAsync(handle, ct);
            Task drainStderr = DrainStderrAsync(handle, ct);

            IHarnessConnection? connection = null;
            try
            {
                connection = await OpenConnectionToleratingClosedPipeAsync(driver, spec, lineWriter, ct)
                    .ConfigureAwait(false);

                Task waitExit = handle.WaitForExitAsync(ct);
                await Task.WhenAny(
                    waitExit,
                    Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, ct)).ConfigureAwait(false);
            }
            finally
            {
                await CleanupConnectionAndProcessAsync(connection, handle).ConfigureAwait(false);
                await Task.WhenAll(drainStdout, drainStderr).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static async Task<IHarnessConnection?> OpenConnectionToleratingClosedPipeAsync(
        IHarnessDriver driver,
        HarnessStartSpec spec,
        ILineWriter lineWriter,
        CancellationToken ct)
    {
        try
        {
            IHarnessConnection connection = await driver
                .OpenConnectionAsync(spec, lineWriter, DenyAllPermissionCallback.Instance, ct)
                .ConfigureAwait(false);

            await Assert.That(connection).IsNotNull();
            await Assert.That(connection.VendorSessionId).IsNotNull().And.IsNotEmpty();
            return connection;
        }
        catch (IOException)
        {
            // An unauthenticated CLI may close stdin immediately after rejecting the session.
            return null;
        }
    }

    private static async Task CleanupConnectionAndProcessAsync(
        IHarnessConnection? connection,
        IProcessHandle handle)
    {
        if (connection is not null)
        {
            try
            {
                await connection.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Process may already have exited or rejected unauthenticated input.
            }

            if (connection is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (connection is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        await TerminateProcessAsync(handle).ConfigureAwait(false);
    }

    private static async Task AssertEnvironmentStrictlyIsolatedAsync(
        IReadOnlyDictionary<string, string> environment,
        AgentProviderId providerId,
        string configDir,
        string tempDir)
    {
        string? hostHome = Environment.GetEnvironmentVariable("HOME");
        string[] isolatedConfigVars =
        [
            "HOME",
            "XDG_CONFIG_HOME",
            "XDG_DATA_HOME",
            "XDG_STATE_HOME",
            "XDG_CACHE_HOME",
        ];

        foreach (string key in isolatedConfigVars)
        {
            await Assert.That(environment.TryGetValue(key, out string? value)).IsTrue();
            await Assert.That(IsUnderDirectory(value!, configDir)).IsTrue();
            if (!string.IsNullOrWhiteSpace(hostHome))
            {
                await Assert.That(string.Equals(Path.GetFullPath(value!), Path.GetFullPath(hostHome), StringComparison.Ordinal)).IsFalse();
                await Assert.That(IsUnderDirectory(value!, Path.Combine(hostHome, ".claude"))).IsFalse();
                await Assert.That(IsUnderDirectory(value!, Path.Combine(hostHome, ".grok"))).IsFalse();
                await Assert.That(IsUnderDirectory(value!, Path.Combine(hostHome, ".gemini"))).IsFalse();
            }
        }

        await Assert.That(IsUnderDirectory(environment["TMPDIR"], tempDir)).IsTrue();

        if (providerId == AgentProviderId.Claude)
        {
            await Assert.That(IsUnderDirectory(environment["CLAUDE_CONFIG_DIR"], configDir)).IsTrue();
        }
        else if (providerId == AgentProviderId.Grok)
        {
            await Assert.That(IsUnderDirectory(environment["GROK_HOME"], configDir)).IsTrue();
        }
    }

    private static void EnsureIsolatedDirectoriesExist(IReadOnlyDictionary<string, string> environment)
    {
        string[] dirKeys =
        [
            "HOME",
            "XDG_CONFIG_HOME",
            "XDG_DATA_HOME",
            "XDG_STATE_HOME",
            "XDG_CACHE_HOME",
            "TMPDIR",
            "CLAUDE_CONFIG_DIR",
            "GROK_HOME",
        ];

        foreach (string key in dirKeys)
        {
            if (environment.TryGetValue(key, out string? path) && !string.IsNullOrWhiteSpace(path))
            {
                Directory.CreateDirectory(path);
            }
        }
    }

    private static async Task TerminateProcessAsync(IProcessHandle handle)
    {
        try
        {
            await handle.SignalAsync(ProcessSignal.Terminate, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return;
        }

        try
        {
            using CancellationTokenSource waitCts = new(TimeSpan.FromSeconds(2));
            await handle.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException)
        {
            // Escalate to SIGKILL below.
        }

        try
        {
            await handle.SignalAsync(ProcessSignal.Kill, CancellationToken.None).ConfigureAwait(false);
            using CancellationTokenSource killWaitCts = new(TimeSpan.FromSeconds(2));
            await handle.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            // Best-effort process cleanup.
        }
    }

    private static async Task DrainStdoutAsync(IProcessHandle handle, CancellationToken ct)
    {
        try
        {
            await foreach (TimestampedLine _ in handle.ReadLinesAsync(afterLine: 0, ct).ConfigureAwait(false))
            {
                // Drain stdout concurrently to prevent pipe deadlock.
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on test cleanup.
        }
    }

    private static async Task DrainStderrAsync(IProcessHandle handle, CancellationToken ct)
    {
        try
        {
            await foreach (string _ in handle.ReadStderrAsync(ct).ConfigureAwait(false))
            {
                // Drain stderr concurrently to prevent pipe deadlock.
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on test cleanup.
        }
    }

    private static bool IsUnderDirectory(string candidatePath, string rootDirectory)
    {
        string fullCandidate = Path.GetFullPath(candidatePath);
        string fullRoot = Path.GetFullPath(rootDirectory);
        if (string.Equals(fullCandidate, fullRoot, StringComparison.Ordinal))
        {
            return true;
        }

        string rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : string.Concat(fullRoot, Path.DirectorySeparatorChar);
        return fullCandidate.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }

    private static void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort scratch cleanup.
        }
    }

    private sealed class DenyAllPermissionCallback : IRuntimePermissionCallback
    {
        public static readonly DenyAllPermissionCallback Instance = new();

        public ValueTask<ToolPermissionDecision> EvaluateAsync(
            ToolPermissionRequest request,
            CancellationToken ct = default)
            => ValueTask.FromResult(new ToolPermissionDecision(Allowed: false, Reason: "Scratch probe denies all tools."));
    }
}
