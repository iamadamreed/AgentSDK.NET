using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Claude;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class BundleMaterializerTests
{
    [Test]
    public async Task MaterializeAsync_Stages_Claude_Antigravity_Grok_With_0755_Symlinks_And_Clean_WorkingDirectory()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string workingDir = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workingDir);

            AgentPackage agent = CreateDotnetExpertAgent();
            SkillPackage bitwarden = CreateBitwardenSkill();
            SkillPackage alphaSkill = CreateAlphaSkill();
            AgentPackage reviewerSubagent = CreateReviewerSubagent();
            CanonicalMcpServer[] servers = CreateMcpServers();
            BundleMaterializer materializer = new();

            // Claude
            await VerifyClaudeBundleAsync(tempRoot, workingDir, agent, bitwarden, alphaSkill, reviewerSubagent, servers, materializer)
                .ConfigureAwait(false);

            // Antigravity
            await VerifyAntigravityBundleAsync(tempRoot, agent, bitwarden, alphaSkill, reviewerSubagent, servers, materializer)
                .ConfigureAwait(false);

            // Grok
            await VerifyGrokBundleAsync(tempRoot, agent, bitwarden, alphaSkill, reviewerSubagent, servers, materializer)
                .ConfigureAwait(false);

            // ZERO files created inside the target WorkingDirectory.
            string[] workspaceEntries = Directory.GetFileSystemEntries(workingDir, "*", SearchOption.AllDirectories);
            await Assert.That(workspaceEntries.Length).IsEqualTo(0);
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task VerifyClaudeBundleAsync(
        string tempRoot,
        string workingDir,
        AgentPackage agent,
        SkillPackage bitwarden,
        SkillPackage alphaSkill,
        AgentPackage reviewerSubagent,
        CanonicalMcpServer[] servers,
        BundleMaterializer materializer)
    {
        string claudeConfigDir = Path.Combine(tempRoot, "claude-session");
        BundleMaterializationResult claudeResult = await materializer.MaterializeAsync(new BundleMaterializationRequest
        {
            Provider = AgentProviderId.Claude,
            Agent = agent,
            Skills = [bitwarden, alphaSkill],
            McpServers = servers,
            Subagents = [reviewerSubagent],
            ConfigDirectory = claudeConfigDir,
        }).ConfigureAwait(false);

        await Assert.That(claudeResult.Bundle.PluginDirectory).IsNull();
        string expectedClaudeConfigEnv = Path.Combine(claudeConfigDir, "claude");
        string expectedClaudeSkillsDir = Path.Combine(expectedClaudeConfigEnv, "skills");
        await Assert.That(claudeResult.Bundle.ExtraEnvironment["CLAUDE_CONFIG_DIR"]).IsEqualTo(expectedClaudeConfigEnv);
        await Assert.That(claudeResult.Bundle.ExtraEnvironment[SkillMaterializer.SkillsDirectoryEnvironmentVariable]).IsEqualTo(expectedClaudeSkillsDir);
        await Assert.That(File.Exists(Path.Combine(expectedClaudeSkillsDir, "bitwarden", "SKILL.md"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(expectedClaudeSkillsDir, "alpha", "SKILL.md"))).IsTrue();
        await Assert.That(claudeResult.Bundle.McpConfigPath).IsNotNull();

        await VerifyUnixExecutableAndSymlinkAsync(
            claudeConfigDir,
            Path.Combine(expectedClaudeSkillsDir, "bitwarden", "bin", "bw-run"),
            claudeResult.Bundle.SkillBinDirectory!).ConfigureAwait(false);

        // ClaudeHarnessDriver must NOT pass --plugin-dir for pure skills.
        string dummyClaudeExe = CreateExecutableFile(Path.Combine(tempRoot, "bin", "claude"));
        ClaudeHarnessDriver claudeDriver = new(dummyClaudeExe);
        AgentLaunchPlan claudePlan = claudeDriver.PlanLaunch(new HarnessStartSpec
        {
            SessionId = new SessionId("sess-claude-skills"),
            VendorSessionId = "vendor-1",
            Mode = StartMode.New,
            AgentEpoch = 1,
            WorkingDirectory = workingDir,
            ConfigDirectory = claudeConfigDir,
            TempDirectory = Path.Combine(tempRoot, "tmp-claude"),
            SystemPromptSnapshot = agent.SystemPrompt,
            Bundle = claudeResult.Bundle,
            McpServers = claudeResult.McpServers,
            AllowedTools = claudeResult.ToolPolicy.AllowedTools,
            DisallowedTools = claudeResult.ToolPolicy.DisallowedTools,
        });
        await Assert.That(claudePlan.Arguments).DoesNotContain("--plugin-dir");
    }

    private static async Task VerifyAntigravityBundleAsync(
        string tempRoot,
        AgentPackage agent,
        SkillPackage bitwarden,
        SkillPackage alphaSkill,
        AgentPackage reviewerSubagent,
        CanonicalMcpServer[] servers,
        BundleMaterializer materializer)
    {
        string agyConfigDir = Path.Combine(tempRoot, "agy-session");
        BundleMaterializationResult agyResult = await materializer.MaterializeAsync(new BundleMaterializationRequest
        {
            Provider = AgentProviderId.Antigravity,
            Agent = agent,
            Skills = [bitwarden, alphaSkill],
            McpServers = servers,
            Subagents = [reviewerSubagent],
            ConfigDirectory = agyConfigDir,
        }).ConfigureAwait(false);

        await Assert.That(agyResult.Bundle.PluginDirectory).IsNull();
        string agySkillsJsonPath = Path.Combine(agyConfigDir, "home", ".gemini", "config", "skills.json");
        await Assert.That(File.Exists(agySkillsJsonPath)).IsTrue();
        await Assert.That(agyResult.Bundle.McpConfigPath).IsNotNull();
        string agyMcpJson = await File.ReadAllTextAsync(agyResult.Bundle.McpConfigPath!, Encoding.UTF8).ConfigureAwait(false);
        await Assert.That(agyMcpJson).DoesNotContain("\"type\"");
        await VerifyUnixExecutableAndSymlinkAsync(
            agyConfigDir,
            Path.Combine(agyConfigDir, "skills", "bitwarden", "bin", "bw-run"),
            agyResult.Bundle.SkillBinDirectory!).ConfigureAwait(false);
    }

    private static async Task VerifyGrokBundleAsync(
        string tempRoot,
        AgentPackage agent,
        SkillPackage bitwarden,
        SkillPackage alphaSkill,
        AgentPackage reviewerSubagent,
        CanonicalMcpServer[] servers,
        BundleMaterializer materializer)
    {
        string grokConfigDir = Path.Combine(tempRoot, "grok-session");
        BundleMaterializationResult grokResult = await materializer.MaterializeAsync(new BundleMaterializationRequest
        {
            Provider = AgentProviderId.Grok,
            Agent = agent,
            Skills = [bitwarden, alphaSkill],
            McpServers = servers,
            Subagents = [reviewerSubagent],
            ConfigDirectory = grokConfigDir,
        }).ConfigureAwait(false);

        await Assert.That(grokResult.Bundle.PluginDirectory).IsEqualTo(Path.Combine(grokConfigDir, "plugin"));
        await Assert.That(File.Exists(Path.Combine(grokConfigDir, "plugin", "skills", "bitwarden", "SKILL.md"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(grokConfigDir, "grok-home", "agents", "reviewer.md"))).IsTrue();
        await Assert.That(grokResult.Bundle.McpConfigPath).IsNotNull();
        string grokMcpJson = await File.ReadAllTextAsync(grokResult.Bundle.McpConfigPath!, Encoding.UTF8).ConfigureAwait(false);
        await Assert.That(grokMcpJson).Contains("\"type\": \"http\"");
        await VerifyUnixExecutableAndSymlinkAsync(
            grokConfigDir,
            Path.Combine(grokConfigDir, "plugin", "skills", "bitwarden", "bin", "bw-run"),
            grokResult.Bundle.SkillBinDirectory!).ConfigureAwait(false);
    }

    [Test]
    public async Task MaterializeAsync_Produces_Byte_Identical_Sorted_Json_Regardless_Of_Input_Order()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            (AgentPackage agent, SkillPackage skillA, SkillPackage skillB, AgentPackage subA, AgentPackage subB, CanonicalMcpServer serverA, CanonicalMcpServer serverZ) =
                CreateDeterminismFixtures();

            BundleMaterializer materializer = new();

            BundleMaterializationResult r1 = await materializer.MaterializeAsync(new BundleMaterializationRequest
            {
                Provider = AgentProviderId.Claude,
                Agent = agent,
                Skills = [skillB, skillA],
                McpServers = [serverZ, serverA],
                Subagents = [subA, subB],
                ConfigDirectory = Path.Combine(tempRoot, "run1"),
            }).ConfigureAwait(false);

            BundleMaterializationResult r2 = await materializer.MaterializeAsync(new BundleMaterializationRequest
            {
                Provider = AgentProviderId.Claude,
                Agent = agent,
                Skills = [skillA, skillB],
                McpServers = [serverA, serverZ],
                Subagents = [subB, subA],
                ConfigDirectory = Path.Combine(tempRoot, "run2"),
            }).ConfigureAwait(false);

            byte[] mcp1 = await File.ReadAllBytesAsync(r1.Bundle.McpConfigPath!).ConfigureAwait(false);
            byte[] mcp2 = await File.ReadAllBytesAsync(r2.Bundle.McpConfigPath!).ConfigureAwait(false);
            await Assert.That(mcp1.AsSpan().SequenceEqual(mcp2)).IsTrue();

            byte[] agents1 = await File.ReadAllBytesAsync(r1.Bundle.AgentsFilePath!).ConfigureAwait(false);
            byte[] agents2 = await File.ReadAllBytesAsync(r2.Bundle.AgentsFilePath!).ConfigureAwait(false);
            await Assert.That(agents1.AsSpan().SequenceEqual(agents2)).IsTrue();

            using JsonDocument mcpDoc = JsonDocument.Parse(mcp1);
            List<string> serverNames = [.. mcpDoc.RootElement.GetProperty("mcpServers").EnumerateObject().Select(static p => p.Name)];
            await Assert.That(serverNames[0]).IsEqualTo("alpha-mcp");
            await Assert.That(serverNames[1]).IsEqualTo("zeta-mcp");
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static (AgentPackage Agent, SkillPackage SkillA, SkillPackage SkillB, AgentPackage SubA, AgentPackage SubB, CanonicalMcpServer ServerA, CanonicalMcpServer ServerZ) CreateDeterminismFixtures()
    {
        AgentPackage subB = new()
        {
            Slug = "auditor",
            Version = "1.0.0",
            DisplayName = "Auditor",
            Description = "Audits code.",
            SystemPrompt = "Audit carefully.",
            Model = new ModelIntent(ModelTier.FastScout),
            Skills = ["bitwarden", "alpha"],
            Tools = new ToolPolicySpec(),
        };

        CanonicalMcpServer serverZ = new StreamableHttpMcpServer
        {
            Name = "zeta-mcp",
            Endpoint = new Uri("http://127.0.0.1:9002/mcp"),
            StaticHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Z"] = "2", ["X-A"] = "1" },
        };

        CanonicalMcpServer serverA = new StdioMcpServer
        {
            Name = "alpha-mcp",
            Command = "tool-bin",
            Args = ["--stdio"],
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["Z_VAR"] = "z", ["A_VAR"] = "a" },
        };

        return (CreateDotnetExpertAgent(), CreateAlphaSkill(), CreateBitwardenSkill(), CreateReviewerSubagent(), subB, serverA, serverZ);
    }

    private static async Task VerifyUnixExecutableAndSymlinkAsync(
        string configRoot,
        string binPath,
        string skillBinDir)
    {
        await Assert.That(File.Exists(binPath)).IsTrue();
        await Assert.That(skillBinDir).IsEqualTo(Path.Combine(configRoot, SkillMaterializer.SkillBinDirectoryName));

        string linkPath = Path.Combine(skillBinDir, "bw-run");
        FileInfo linkInfo = new(linkPath);
        await Assert.That(linkInfo.LinkTarget).IsEqualTo(binPath);

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(binPath);
            UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            await Assert.That(mode).IsEqualTo(expected);
        }
    }

    private static AgentPackage CreateDotnetExpertAgent() => new()
    {
        Slug = "dotnet-expert",
        Version = "1.0.0",
        DisplayName = ".NET Expert",
        Description = "Builds .NET solutions.",
        SystemPrompt = "Be precise.",
        Model = new ModelIntent(ModelTier.BalancedCoding),
        Skills = ["bitwarden", "alpha"],
        McpServers = ["docs-mcp", "local-mcp"],
        Tools = new ToolPolicySpec
        {
            Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch, ToolCapability.ShellExec, ToolCapability.McpAccess],
            AllowedShellPrefixes = ["dotnet test"],
        },
    };

    private static SkillPackage CreateBitwardenSkill()
    {
        byte[] scriptBytes = Encoding.UTF8.GetBytes("#!/bin/sh\necho ok\n");
        byte[] refBytes = Encoding.UTF8.GetBytes("# Reference\n");
        string scriptSha = Convert.ToHexStringLower(SHA256.HashData(scriptBytes));
        string refSha = Convert.ToHexStringLower(SHA256.HashData(refBytes));
        return new SkillPackage
        {
            Name = "bitwarden",
            Version = "1.0.0",
            Description = "Bitwarden secret helper.",
            BodyMarkdown = "Use `bw-run`.",
            RequiredToolGrants =
            [
                new ToolCapabilityGrant(ToolCapability.ShellExec, "bw-run", "Bash(.claude/skills/bitwarden/bin/bw-run:*)"),
            ],
            Files =
            [
                new SkillFileEntry("bin/bw-run", IsExecutable: true, Sha256: scriptSha, SizeBytes: scriptBytes.Length),
                new SkillFileEntry("references/usage.md", IsExecutable: false, Sha256: refSha, SizeBytes: refBytes.Length),
            ],
            FileContents = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["bin/bw-run"] = scriptBytes,
                ["references/usage.md"] = refBytes,
            },
        };
    }

    private static SkillPackage CreateAlphaSkill() => new()
    {
        Name = "alpha",
        Version = "1.0.0",
        Description = "Alpha skill.",
        BodyMarkdown = "Alpha instructions.",
    };

    private static AgentPackage CreateReviewerSubagent() => new()
    {
        Slug = "reviewer",
        Version = "1.0.0",
        DisplayName = "Reviewer",
        Description = "Reviews changes.",
        SystemPrompt = "Review thoroughly.",
        Model = new ModelIntent(ModelTier.FastScout),
        Skills = ["alpha"],
        Tools = new ToolPolicySpec(),
    };

    private static CanonicalMcpServer[] CreateMcpServers() =>
    [
        new StreamableHttpMcpServer
        {
            Name = "docs-mcp",
            Endpoint = new Uri("http://127.0.0.1:9001/mcp"),
            StaticHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["X-Client"] = "agentsdk",
            },
        },
        new StdioMcpServer
        {
            Name = "local-mcp",
            Command = "local-tool",
            Args = ["--serve"],
        },
    ];

    private static string CreateExecutableFile(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, "#!/bin/sh\nexit 0\n", Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return filePath;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-mat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
