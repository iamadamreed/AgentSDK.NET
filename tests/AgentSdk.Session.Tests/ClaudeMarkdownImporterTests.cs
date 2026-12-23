using System.Text;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class ClaudeMarkdownImporterTests
{
    private const string BitwardenSkillMarkdown = """
        ---
        name: bitwarden
        description: Retrieve secrets securely through the local Bitwarden helper.
        allowed-tools:
          - Read
          - Bash(.claude/skills/bitwarden/bin/bw-run:*)
          - mcp__vault__lookup
        required-toolchains:
          - bw>=2025.1.0
        required-host-capabilities:
          - secret-agent
        ---
        # Bitwarden Skill

        Current daemon status: !`bw-daemon status`

        Always invoke `.claude/skills/bitwarden/bin/bw-run get item` instead of calling raw CLI binaries.
        See `.claude/skills/bitwarden/references/setup.md` for bootstrap instructions.
        """;

    private const string DotnetAgentMarkdown = """
        ---
        name: dotnet-expert
        display-name: .NET Expert
        description: Implements modern AOT-safe .NET libraries.
        model: opus
        skills:
          - bitwarden
          - dotnet-aot
        mcp-servers:
          - docs
          - build-tools
        tools:
          - Read
          - Grep
          - Edit
          - Bash(dotnet build:*)
        disallowedTools:
          - WebSearch
        required-toolchains:
          - dotnet>=10.0.0
        placement-tags:
          - unix
          - sdk
        ---
        Use `.claude/skills/bitwarden/bin/bw-run` when a secret is required.
        Consult `.claude/skills/dotnet-aot/references/rules.md` before finishing.
        """;

    [Test]
    public async Task ImportSkillMarkdown_Normalizes_Bitwarden_Case_Study()
    {
        SkillPackage skill = ClaudeMarkdownImporter.ImportSkillMarkdown(BitwardenSkillMarkdown, version: "2.1.0");

        await Assert.That(skill.Name).IsEqualTo("bitwarden");
        await Assert.That(skill.Version).IsEqualTo("2.1.0");
        await Assert.That(skill.Description).Contains("Bitwarden");

        // allowed-tools -> canonical ToolCapabilityGrants with path rewrite
        await Assert.That(skill.RequiredToolGrants.Count).IsEqualTo(3);
        await Assert.That(skill.RequiredToolGrants[0].Capability).IsEqualTo(ToolCapability.FileRead);
        await Assert.That(skill.RequiredToolGrants[1].Capability).IsEqualTo(ToolCapability.ShellExec);
        await Assert.That(skill.RequiredToolGrants[1].Pattern).IsEqualTo("bw-run");
        await Assert.That(skill.RequiredToolGrants[1].RawDeclaration).IsEqualTo("Bash(.claude/skills/bitwarden/bin/bw-run:*)");
        await Assert.That(skill.RequiredToolGrants[2].Capability).IsEqualTo(ToolCapability.McpAccess);

        // Path rewrites inside body
        await Assert.That(skill.BodyMarkdown).Contains("`bw-run get item`");
        await Assert.That(skill.BodyMarkdown).Contains("$AGENTSDK_SKILLS_DIR/bitwarden/references/setup.md");
        await Assert.That(skill.BodyMarkdown).DoesNotContain(".claude/skills/");

        // Inline !`bw-daemon status` preprocessor -> StatusProbes + cache-safe prose
        await Assert.That(skill.StatusProbes.Count).IsEqualTo(1);
        await Assert.That(skill.StatusProbes[0].Executable).IsEqualTo("bw-daemon");
        await Assert.That(skill.StatusProbes[0].Args).Contains("status");
        await Assert.That(skill.StatusProbes[0].Name).IsEqualTo("bw-daemon-status");
        await Assert.That(skill.BodyMarkdown).DoesNotContain("!`");
        await Assert.That(skill.BodyMarkdown).Contains("Run `bw-daemon status` to check current status.");

        // Toolchains & host capabilities
        await Assert.That(skill.RequiredToolchains.Count).IsEqualTo(1);
        await Assert.That(skill.RequiredToolchains[0].Name).IsEqualTo("bw");
        await Assert.That(skill.RequiredToolchains[0].VersionRange).IsEqualTo(">=2025.1.0");
        await Assert.That(skill.RequiredHostCapabilities).Contains("secret-agent");
    }

    [Test]
    public async Task ImportSkillDirectory_Loads_Supporting_Files_And_Sha256()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string skillDir = Path.Combine(tempRoot, "bitwarden");
            string binDir = Path.Combine(skillDir, "bin");
            string refsDir = Path.Combine(skillDir, "references");
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(refsDir);

            await File.WriteAllTextAsync(Path.Combine(skillDir, "SKILL.md"), BitwardenSkillMarkdown, Encoding.UTF8)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(binDir, "bw-run"), "#!/bin/sh\necho ok\n", Encoding.UTF8)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(refsDir, "setup.md"), "# Setup\n", Encoding.UTF8)
                .ConfigureAwait(false);

            SkillPackage skill = ClaudeMarkdownImporter.ImportSkillDirectory(skillDir, version: "1.2.3");

            await Assert.That(skill.Name).IsEqualTo("bitwarden");
            await Assert.That(skill.BundleSha256).IsNotNull();
            await Assert.That(skill.BundleSha256!.Length).IsEqualTo(64);
            await Assert.That(skill.FileContents.ContainsKey("bin/bw-run")).IsTrue();
            await Assert.That(skill.FileContents.ContainsKey("references/setup.md")).IsTrue();
            await Assert.That(skill.Files.Any(static f => string.Equals(f.RelativePath, "bin/bw-run", StringComparison.Ordinal) && f.IsExecutable)).IsTrue();
            await Assert.That(skill.StatusProbes.Count).IsEqualTo(1);
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task ImportAgentFile_Imports_Claude_Agent_Markdown_And_Rewrites_Paths()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string agentsDir = Path.Combine(tempRoot, ".claude", "agents");
            Directory.CreateDirectory(agentsDir);
            string agentPath = Path.Combine(agentsDir, "dotnet-expert.md");
            await File.WriteAllTextAsync(agentPath, DotnetAgentMarkdown, Encoding.UTF8).ConfigureAwait(false);

            AgentPackage agent = ClaudeMarkdownImporter.ImportAgentFile(agentPath, version: "1.0.0");

            await Assert.That(agent.Slug).IsEqualTo("dotnet-expert");
            await Assert.That(agent.DisplayName).IsEqualTo(".NET Expert");
            await Assert.That(agent.Model.Tier).IsEqualTo(ModelTier.FrontierReasoning);
            await Assert.That(agent.Skills).IsEquivalentTo(["bitwarden", "dotnet-aot"]);
            await Assert.That(agent.McpServers).IsEquivalentTo(["build-tools", "docs"]);
            await Assert.That(agent.Tools.Allowed).Contains(ToolCapability.FileRead);
            await Assert.That(agent.Tools.Allowed).Contains(ToolCapability.FileSearch);
            await Assert.That(agent.Tools.Allowed).Contains(ToolCapability.FileWrite);
            await Assert.That(agent.Tools.Allowed).Contains(ToolCapability.ShellExec);
            await Assert.That(agent.Tools.AllowedShellPrefixes).Contains("dotnet build");
            await Assert.That(agent.Tools.Denied).Contains(ToolCapability.WebSearch);
            await Assert.That(agent.RequiredToolchains.Count).IsEqualTo(1);
            await Assert.That(agent.RequiredToolchains[0].Name).IsEqualTo("dotnet");
            await Assert.That(agent.PlacementTags).IsEquivalentTo(["sdk", "unix"]);
            await Assert.That(agent.SystemPrompt).Contains("`bw-run`");
            await Assert.That(agent.SystemPrompt).Contains("$AGENTSDK_SKILLS_DIR/dotnet-aot/references/rules.md");
            await Assert.That(agent.SystemPrompt).DoesNotContain(".claude/skills/");
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task RewriteClaudeSkillPaths_Handles_Bin_And_Resource_Paths()
    {
        string input = "Call .claude/skills/bitwarden/bin/bw-run and read .claude/skills/bitwarden/guide.md";
        string rewritten = ClaudeMarkdownImporter.RewriteClaudeSkillPaths(input);

        await Assert.That(rewritten).IsEqualTo("Call bw-run and read $AGENTSDK_SKILLS_DIR/bitwarden/guide.md");
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-importer-{Guid.NewGuid():N}");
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
