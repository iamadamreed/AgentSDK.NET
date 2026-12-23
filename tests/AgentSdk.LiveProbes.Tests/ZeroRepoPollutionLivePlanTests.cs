using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Git;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.LiveProbes.Tests;

[NotInParallel("LocalProcessHost")]
public sealed class ZeroRepoPollutionLivePlanTests
{
    private static readonly Uri s_loopbackMcpEndpoint = new("http://127.0.0.1:18432/mcp");

    [Test]
    public Task Claude_PlanLaunch_Leaves_Git_Repository_Clean()
        => VerifyZeroRepoPollutionAsync(new ClaudeHarnessDriver());

    [Test]
    public Task Antigravity_PlanLaunch_Leaves_Git_Repository_Clean()
        => VerifyZeroRepoPollutionAsync(new AntigravityHarnessDriver());

    [Test]
    public Task Grok_PlanLaunch_Leaves_Git_Repository_Clean()
        => VerifyZeroRepoPollutionAsync(new GrokHarnessDriver());

    private static async Task VerifyZeroRepoPollutionAsync(IHarnessDriver driver)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        string scratchRoot = Path.Combine(
            Path.GetTempPath(),
            string.Concat("agentsdk-zero-pollution-", Guid.NewGuid().ToString("N")));

        string repoDir = Path.Combine(scratchRoot, "repo");
        string sessionConfigDir = Path.Combine(scratchRoot, "session-config");
        string tempDir = Path.Combine(scratchRoot, "tmp");

        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(sessionConfigDir);
        Directory.CreateDirectory(tempDir);

        try
        {
            LocalProcessHost processHost = new();
            LocalProcessCommandProbeRunner runner = new(processHost);
            string gitExecutable = await ResolveGitExecutableAsync(runner, cts.Token).ConfigureAwait(false);
            SafeGitWorkspaceCloner cloner = new(processHost, gitExecutable);

            await InitializeGitRepositoryAsync(cloner, repoDir, cts.Token).ConfigureAwait(false);

            BundleMaterializationResult materialized = await MaterializeTestBundleAsync(
                driver.ProviderId,
                sessionConfigDir,
                cts.Token).ConfigureAwait(false);

            HarnessStartSpec spec = CreateStartSpec(repoDir, sessionConfigDir, tempDir, materialized);

            AgentLaunchPlan? plan = TryPlanLaunch(driver, spec);
            if (plan is null)
            {
                return;
            }

            await Assert.That(plan.WorkingDirectory).IsEqualTo(repoDir);
            await AssertIsolatedEnvironmentAsync(plan.Environment, driver.ProviderId, sessionConfigDir, tempDir)
                .ConfigureAwait(false);
            await WriteAndVerifyPreLaunchFilesAsync(plan.PreLaunchFiles, sessionConfigDir, repoDir, cts.Token)
                .ConfigureAwait(false);

            (int statusExitCode, string statusStdout) = await runner
                .RunInDirectoryAsync(gitExecutable, ["status", "--porcelain"], repoDir, cts.Token)
                .ConfigureAwait(false);

            await Assert.That(statusExitCode).IsEqualTo(0);
            await Assert.That(statusStdout.Trim()).IsEqualTo(string.Empty);
        }
        finally
        {
            TryDeleteDirectory(scratchRoot);
        }
    }

    private static HarnessStartSpec CreateStartSpec(
        string repoDir,
        string sessionConfigDir,
        string tempDir,
        BundleMaterializationResult materialized)
        => new()
        {
            SessionId = new SessionId("zero-pollution-probe"),
            AgentEpoch = 1,
            VendorSessionId = Guid.NewGuid().ToString("D"),
            Mode = StartMode.New,
            WorkingDirectory = repoDir,
            ConfigDirectory = sessionConfigDir,
            TempDirectory = tempDir,
            SystemPromptSnapshot = "You are a synthetic dotnet-expert verification agent.",
            Bundle = materialized.Bundle,
            McpServers = materialized.McpServers,
            AllowedTools = materialized.ToolPolicy.AllowedTools,
            DisallowedTools = materialized.ToolPolicy.DisallowedTools,
        };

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

    private static async Task WriteAndVerifyPreLaunchFilesAsync(
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> preLaunchFiles,
        string sessionConfigDir,
        string repoDir,
        CancellationToken ct)
    {
        foreach (KeyValuePair<string, ReadOnlyMemory<byte>> preLaunchFile in preLaunchFiles)
        {
            string fullPath = Path.GetFullPath(preLaunchFile.Key);
            await Assert.That(IsUnderDirectory(fullPath, sessionConfigDir)).IsTrue();
            await Assert.That(IsUnderDirectory(fullPath, repoDir)).IsFalse();

            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await File.WriteAllBytesAsync(fullPath, preLaunchFile.Value.ToArray(), ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> ResolveGitExecutableAsync(
        LocalProcessCommandProbeRunner runner,
        CancellationToken ct)
    {
        WorkerToolchainProbe probe = new(runner);
        IReadOnlyList<InstalledToolchain> installed = await probe.ProbeAsync(["git"], ct).ConfigureAwait(false);
        InstalledToolchain? git = installed.FirstOrDefault(static t => string.Equals(t.Name, "git", StringComparison.Ordinal));
        if (git is null)
        {
            Skip.Test("git executable not found on PATH.");
            throw new InvalidOperationException("Unreachable after Skip.Test.");
        }

        return git.ResolvedPath;
    }

    private static async Task InitializeGitRepositoryAsync(
        SafeGitWorkspaceCloner cloner,
        string repoDir,
        CancellationToken ct)
    {
        ProcessExitInfo initExit = await cloner
            .RunSafeGitCommandAsync(repoDir, ["init", "--initial-branch=main"], ct)
            .ConfigureAwait(false);
        await Assert.That(initExit.ExitCode).IsEqualTo(0);

        string readmePath = Path.Combine(repoDir, "README.md");
        await File.WriteAllTextAsync(readmePath, "# Synthetic Probe Repo\n", Encoding.UTF8, ct).ConfigureAwait(false);

        ProcessExitInfo addExit = await cloner
            .RunSafeGitCommandAsync(repoDir, ["add", "README.md"], ct)
            .ConfigureAwait(false);
        await Assert.That(addExit.ExitCode).IsEqualTo(0);

        ProcessExitInfo commitExit = await cloner
            .RunSafeGitCommandAsync(
                repoDir,
                [
                    "-c", "user.name=AgentSdk Test",
                    "-c", "user.email=test@example.invalid",
                    "commit",
                    "--message=Initial commit",
                ],
                ct)
            .ConfigureAwait(false);
        await Assert.That(commitExit.ExitCode).IsEqualTo(0);
    }

    private static async Task<BundleMaterializationResult> MaterializeTestBundleAsync(
        AgentProviderId providerId,
        string sessionConfigDir,
        CancellationToken ct)
    {
        AgentPackage agent = new()
        {
            Slug = "dotnet-expert",
            DisplayName = "Dotnet Expert",
            Description = "Synthetic .NET specialist agent for zero-pollution testing.",
            Version = "1.0.0",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            SystemPrompt = "You are a synthetic dotnet-expert verification agent.",
            Skills = ["bitwarden"],
            McpServers = ["loopback-mcp"],
            Tools = new ToolPolicySpec
            {
                Allowed =
                [
                    ToolCapability.FileRead,
                    ToolCapability.FileSearch,
                    ToolCapability.McpAccess,
                ],
            },
        };

        byte[] helperScriptBytes = Encoding.UTF8.GetBytes("#!/bin/sh\necho ok\n");
        string helperSha = Convert.ToHexStringLower(SHA256.HashData(helperScriptBytes));
        SkillPackage bitwardenSkill = new()
        {
            Name = "bitwarden",
            Description = "Synthetic secret-lookup skill package for isolation verification.",
            Version = "1.0.0",
            BodyMarkdown = "Synthetic skill body with zero real credentials.",
            Files =
            [
                new SkillFileEntry("bin/bitwarden-probe", IsExecutable: true, helperSha, helperScriptBytes.LongLength),
            ],
            FileContents = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["bin/bitwarden-probe"] = helperScriptBytes,
            },
        };

        CanonicalMcpServer loopbackMcp = new StreamableHttpMcpServer
        {
            Name = "loopback-mcp",
            Endpoint = s_loopbackMcpEndpoint,
        };

        BundleMaterializer materializer = new();
        return await materializer.MaterializeAsync(
            new BundleMaterializationRequest
            {
                Provider = providerId,
                Agent = agent,
                Skills = [bitwardenSkill],
                McpServers = [loopbackMcp],
                ConfigDirectory = sessionConfigDir,
            },
            ct).ConfigureAwait(false);
    }

    private static async Task AssertIsolatedEnvironmentAsync(
        IReadOnlyDictionary<string, string> environment,
        AgentProviderId providerId,
        string sessionConfigDir,
        string tempDir)
    {
        await Assert.That(IsUnderDirectory(environment["HOME"], sessionConfigDir)).IsTrue();
        await Assert.That(IsUnderDirectory(environment["XDG_CONFIG_HOME"], sessionConfigDir)).IsTrue();
        await Assert.That(IsUnderDirectory(environment["XDG_DATA_HOME"], sessionConfigDir)).IsTrue();
        await Assert.That(IsUnderDirectory(environment["XDG_STATE_HOME"], sessionConfigDir)).IsTrue();
        await Assert.That(IsUnderDirectory(environment["XDG_CACHE_HOME"], sessionConfigDir)).IsTrue();
        await Assert.That(IsUnderDirectory(environment["TMPDIR"], tempDir)).IsTrue();

        if (providerId == AgentProviderId.Claude)
        {
            await Assert.That(IsUnderDirectory(environment["CLAUDE_CONFIG_DIR"], sessionConfigDir)).IsTrue();
        }
        else if (providerId == AgentProviderId.Grok)
        {
            await Assert.That(IsUnderDirectory(environment["GROK_HOME"], sessionConfigDir)).IsTrue();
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
}
