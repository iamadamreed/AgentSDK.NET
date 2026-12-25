using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Tools;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class M10CapabilitiesHardeningTests
{
    [Test]
    public async Task ToolPolicyCompiler_Uses_Verified_Grok_Native_Tool_Names()
    {
        ToolPolicyCompiler compiler = new();
        CompiledLaunchToolPolicy policy = compiler.Compile(
            AgentProviderId.Grok,
            new ToolPolicySpec
            {
                Allowed =
                [
                    ToolCapability.FileRead,
                    ToolCapability.FileSearch,
                    ToolCapability.FileWrite,
                    ToolCapability.ShellExec,
                    ToolCapability.WebFetch,
                    ToolCapability.WebSearch,
                ],
            });

        await Assert.That(policy.AllowedTools).Contains("read_file");
        await Assert.That(policy.AllowedTools).Contains("grep");
        await Assert.That(policy.AllowedTools).Contains("list_dir");
        await Assert.That(policy.AllowedTools).Contains("search_replace");
        await Assert.That(policy.AllowedTools).Contains("run_terminal_command");
        await Assert.That(policy.AllowedTools).Contains("web_fetch");
        await Assert.That(policy.AllowedTools).Contains("web_search");
    }

    [Test]
    public async Task BundleMaterializer_Omits_Grok_McpConfig_And_Preserves_Subagent_Model_And_Tools()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-cap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            await VerifyGrokAndClaudeSubagentsAsync(tempRoot).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static async Task VerifyGrokAndClaudeSubagentsAsync(string tempRoot)
    {
        BundleMaterializer materializer = new();
        AgentPackage rootAgent = CreateAgent("builder", ModelTier.BalancedCoding, null, [ToolCapability.FileRead]);
        AgentPackage subagent = CreateAgent(
            "reviewer",
            ModelTier.FastScout,
            new Dictionary<AgentProviderId, string>
            {
                [AgentProviderId.Claude] = "haiku",
                [AgentProviderId.Grok] = "grok-4.5",
            },
            [ToolCapability.FileRead, ToolCapability.FileSearch]);
        CanonicalMcpServer[] servers =
        [
            new StreamableHttpMcpServer { Name = "bus", Endpoint = new Uri("https://example.invalid/mcp") },
        ];

        BundleMaterializationResult grokResult = await materializer.MaterializeAsync(new BundleMaterializationRequest
        {
            Provider = AgentProviderId.Grok,
            Agent = rootAgent,
            Skills = [],
            McpServers = servers,
            Subagents = [subagent],
            ConfigDirectory = Path.Combine(tempRoot, "grok"),
        }).ConfigureAwait(false);

        await Assert.That(grokResult.Bundle.McpConfigPath).IsNull();
        string grokAgentMd = await File.ReadAllTextAsync(Path.Combine(grokResult.Bundle.AgentsFilePath!, "reviewer.md")).ConfigureAwait(false);
        await Assert.That(grokAgentMd).Contains("grok-4.5", StringComparison.Ordinal);
        await Assert.That(grokAgentMd).Contains("read_file", StringComparison.Ordinal);

        BundleMaterializationResult claudeResult = await materializer.MaterializeAsync(new BundleMaterializationRequest
        {
            Provider = AgentProviderId.Claude,
            Agent = rootAgent,
            Skills = [],
            McpServers = [],
            Subagents = [subagent],
            ConfigDirectory = Path.Combine(tempRoot, "claude"),
        }).ConfigureAwait(false);

        string claudeAgentsJson = await File.ReadAllTextAsync(claudeResult.Bundle.AgentsFilePath!).ConfigureAwait(false);
        await Assert.That(claudeAgentsJson).Contains("haiku", StringComparison.Ordinal);
        await Assert.That(claudeAgentsJson).Contains("Read", StringComparison.Ordinal);
    }

    private static AgentPackage CreateAgent(
        string slug,
        ModelTier tier,
        IReadOnlyDictionary<AgentProviderId, string>? overrides,
        IReadOnlyList<ToolCapability> allowed) => new()
        {
            Slug = slug,
            Version = "1.0.0",
            DisplayName = slug,
            Description = slug,
            SystemPrompt = $"Prompt for {slug}.",
            Model = new ModelIntent(tier, ProviderModelOverrides: overrides),
            Tools = new ToolPolicySpec { Allowed = allowed },
        };

    [Test]
    public async Task ClaudeMarkdownImporter_Converts_Parenthesized_DisallowedTools_To_DeniedShellPatterns()
    {
        const string markdown = """
            ---
            name: safe-coder
            description: Safe coder agent
            tools: Read, Bash
            disallowedTools: Bash(git push *), Bash(rm -rf:*)
            ---
            Follow instructions carefully.
            """;

        AgentPackage imported = ClaudeMarkdownImporter.ImportAgentMarkdown(markdown);

        await Assert.That(imported.Tools.Allowed).Contains(ToolCapability.ShellExec);
        await Assert.That(imported.Tools.Denied).DoesNotContain(ToolCapability.ShellExec);
        await Assert.That(imported.Tools.DeniedShellPatterns.Count).IsEqualTo(2);
        await Assert.That(imported.Tools.DeniedShellPatterns).Contains("git push");
        await Assert.That(imported.Tools.DeniedShellPatterns).Contains("rm -rf");
    }
}
