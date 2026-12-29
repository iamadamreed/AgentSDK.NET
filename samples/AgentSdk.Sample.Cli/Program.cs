// AgentSdk.Sample.Cli — local, broker-free end-to-end sample demonstrating:
//   1. Core DI registration via AddAgentSdk(...) with sample agents and skills.
//   2. Registering all three concrete harness drivers (Claude, Antigravity, Grok).
//   3. Validating the built-in Issue-to-PR Behavior Tree flow with BehaviorTreeValidator.
//   4. Demonstrating optional step-level NodePlacementSpec (default, capability-routed, strict pin).
//   5. Probing local toolchains (dotnet >=10.0.0, git) via WorkerToolchainProbe.
//   6. Materializing isolated scratch bundles for each provider in a temporary directory
//      and removing the scratch directory on exit (without touching user config directories).
//
// This sample does not spawn live agent sessions or require API keys or a NATS server.
// Run with: dotnet run --project samples/AgentSdk.Sample.Cli

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.BehaviorTree;
using Microsoft.Extensions.DependencyInjection;

// 1. Register core AgentSDK.NET services and in-memory sample capabilities.
ServiceCollection services = new();
services.AddAgentSdk(static options =>
{
    options.IdleSleepTimeout = TimeSpan.FromMinutes(10);
    options.ConfigureCapabilities = RegisterSampleCapabilities;
});

// 2. Register concrete harness drivers using the DI-managed TimeProvider singleton.
services.AddHarnessDriver(static sp => new ClaudeHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(static sp => new AntigravityHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(static sp => new GrokHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));

ServiceProvider serviceProvider = services.BuildServiceProvider();
await using ConfiguredAsyncDisposable _ = serviceProvider.ConfigureAwait(false);

IReadOnlyList<IHarnessDriver> drivers = [.. serviceProvider.GetServices<IHarnessDriver>()];
Console.WriteLine(string.Create(
    CultureInfo.InvariantCulture,
    $"Registered {drivers.Count} harness drivers: {string.Join(", ", drivers.Select(static d => d.ProviderId.Value))}"));

ICapabilityRegistry registry = serviceProvider.GetRequiredService<ICapabilityRegistry>();
AgentPackage dotnetExpert = registry.GetAgent("dotnet-expert")
    ?? throw new InvalidOperationException("Expected 'dotnet-expert' agent to be registered.");
AgentPackage prReviewer = registry.GetAgent("pr-reviewer")
    ?? throw new InvalidOperationException("Expected 'pr-reviewer' agent to be registered.");
SkillPackage bitwardenSkill = registry.GetSkill("bitwarden")
    ?? throw new InvalidOperationException("Expected 'bitwarden' skill to be registered.");

Console.WriteLine(string.Create(
    CultureInfo.InvariantCulture,
    $"Registered {registry.ListAgents().Count} agents and {registry.ListSkills().Count} skills."));

// 3. Statically verify the built-in Issue-to-PR Behavior Tree flow for soundness and bounds.
BehaviorTreeDefinition workflow = SoftwareFactoryFlows.CreateIssueToPrFlow();
BehaviorValidationReport validationReport = BehaviorTreeValidator.Validate(workflow);
if (!validationReport.IsValid)
{
    string details = string.Join("; ", validationReport.Problems.Select(static p => $"{p.Code}@{p.Address}: {p.Message}"));
    throw new InvalidOperationException($"Flow '{workflow.Id}' failed validation: {details}");
}

Console.WriteLine(string.Create(
    CultureInfo.InvariantCulture,
    $"BehaviorTree '{workflow.Id}' v{workflow.Version} verified valid (max tick step bound: {validationReport.MaxTickStepBound}, {validationReport.Problems.Count} problems)."));

string blueprint = BehaviorTreeRenderer.Render(workflow);
string[] blueprintLines = blueprint.Split('\n', StringSplitOptions.RemoveEmptyEntries);
Console.WriteLine("Flow blueprint summary:");
foreach (string line in blueprintLines.Take(8))
{
    Console.WriteLine($"  {line}");
}
if (blueprintLines.Length > 8)
{
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"  ... ({blueprintLines.Length - 8} more lines)"));
}

// 4. Demonstrate optional step-level node placement (zero host coupling until opted in).
DemonstrateOptionalNodePlacement();

// 5. Probe local toolchains required by the sample agent definition.
WorkerToolchainProbe toolchainProbe = serviceProvider.GetRequiredService<WorkerToolchainProbe>();
ToolchainSpec[] requiredToolchains =
[
    new("dotnet", ">=10.0.0"),
    new("git"),
];

IReadOnlyList<InstalledToolchain> installedToolchains = await toolchainProbe
    .ProbeAsync(["dotnet", "git"])
    .ConfigureAwait(false);
IReadOnlyList<ToolchainSpec> missingToolchains = WorkerToolchainProbe.FindMissing(installedToolchains, requiredToolchains);

Console.WriteLine("Toolchain probe results:");
foreach (InstalledToolchain tool in installedToolchains)
{
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"  - {tool.Name} {tool.Version} ({tool.ResolvedPath})"));
}

if (missingToolchains.Count == 0)
{
    Console.WriteLine("All required sample toolchains (dotnet >=10.0.0, git) are satisfied.");
}
else
{
    string missingList = string.Join(
        ", ",
        missingToolchains.Select(static m => m.VersionRange is null ? m.Name : $"{m.Name} {m.VersionRange}"));
    Console.WriteLine($"Missing required toolchains: {missingList}");
}

// 5. Materialize isolated provider bundles under a disposable temp directory and clean up in finally.
IBundleMaterializer materializer = serviceProvider.GetRequiredService<IBundleMaterializer>();
string scratchRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-sample-{Guid.NewGuid():N}");
Directory.CreateDirectory(scratchRoot);

try
{
    AgentProviderId[] providers = [AgentProviderId.Claude, AgentProviderId.Antigravity, AgentProviderId.Grok];
    Console.WriteLine("Materializing isolated scratch bundles:");

    foreach (AgentProviderId provider in providers)
    {
        string configDir = Path.Combine(scratchRoot, provider.Value);
        BundleMaterializationRequest request = new()
        {
            Provider = provider,
            Agent = dotnetExpert,
            ConfigDirectory = configDir,
            Skills = [bitwardenSkill],
            Subagents = [prReviewer],
        };

        BundleMaterializationResult result = await materializer.MaterializeAsync(request).ConfigureAwait(false);
        int fileCount = Directory.EnumerateFiles(configDir, "*", SearchOption.AllDirectories).Count();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  - {provider.Value}: files={fileCount}, pluginDir={(result.Bundle.PluginDirectory is not null ? "yes" : "no")}, agentsFile={(result.Bundle.AgentsFilePath is not null ? "yes" : "no")}, mcpConfig={(result.Bundle.McpConfigPath is not null ? "yes" : "no")}, envVars={result.Bundle.ExtraEnvironment.Count}, allowedTools={result.ToolPolicy.AllowedTools.Count}, disallowedTools={result.ToolPolicy.DisallowedTools.Count}"));
    }
}
finally
{
    try
    {
        if (Directory.Exists(scratchRoot))
        {
            Directory.Delete(scratchRoot, recursive: true);
        }
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"Warning: failed to remove scratch directory '{scratchRoot}': {ex.Message}");
    }
    catch (UnauthorizedAccessException ex)
    {
        Console.Error.WriteLine($"Warning: failed to remove scratch directory '{scratchRoot}': {ex.Message}");
    }
}

Console.WriteLine("Scratch bundle directory cleaned up. Sample completed successfully.");

// Registers the sample agents and skill into the default in-memory capability registry.
static void RegisterSampleCapabilities(ICapabilityRegistry registry)
{
    registry.RegisterAgent(CreateDotnetExpertAgent());
    registry.RegisterAgent(CreatePrReviewerAgent());
    registry.RegisterSkill(CreateBitwardenSkill());
}

static AgentPackage CreateDotnetExpertAgent() => new()
{
    Slug = "dotnet-expert",
    DisplayName = ".NET Expert",
    Version = "1.0.0",
    Description = "Implements and verifies .NET 10/11 changes with NativeAOT and analyzer compliance.",
    SystemPrompt = "You are a .NET engineering specialist. Make minimal, deterministic changes and verify builds and tests.",
    Model = new ModelIntent(ModelTier.BalancedCoding),
    Skills = ["bitwarden"],
    Tools = new ToolPolicySpec
    {
        Allowed =
        [
            ToolCapability.FileRead,
            ToolCapability.FileSearch,
            ToolCapability.FileWrite,
            ToolCapability.ShellExec,
        ],
        AllowedShellPrefixes = ["dotnet ", "git status", "git diff"],
        DeniedShellPatterns = ["git push --force", "rm -rf"],
    },
    RequiredToolchains =
    [
        new ToolchainSpec("dotnet", ">=10.0.0"),
        new ToolchainSpec("git"),
    ],
    Subagents = new SubagentPolicySpec
    {
        AllowDelegation = true,
        AllowCrossModelDelegation = true,
        AllowedSubagents = ["pr-reviewer"],
        MaxDepth = 1,
    },
};

static AgentPackage CreatePrReviewerAgent() => new()
{
    Slug = "pr-reviewer",
    DisplayName = "PR Reviewer",
    Version = "1.0.0",
    Description = "Read-only adversarial reviewer focused on correctness, security, and maintainability.",
    SystemPrompt = "Review candidate diffs critically and report actionable findings without modifying repository files.",
    Model = new ModelIntent(ModelTier.FrontierReasoning),
    Tools = new ToolPolicySpec
    {
        ReadOnlyWorkspace = true,
        Allowed =
        [
            ToolCapability.FileRead,
            ToolCapability.FileSearch,
        ],
        Denied =
        [
            ToolCapability.FileWrite,
            ToolCapability.ShellExec,
        ],
    },
};

static SkillPackage CreateBitwardenSkill()
{
    const string referenceContent = "# Vault Usage\n\nCheck vault status before requesting scoped secrets.\n";
    byte[] referenceBytes = Encoding.UTF8.GetBytes(referenceContent);
    string referenceSha256 = Convert.ToHexStringLower(SHA256.HashData(referenceBytes));

    return new SkillPackage
    {
        Name = "bitwarden",
        Version = "1.0.0",
        Description = "Access scoped secrets from an isolated Bitwarden CLI session.",
        BodyMarkdown = "Use the Bitwarden CLI helper to verify session status and retrieve only explicitly approved secret items.",
        RequiredHostCapabilities = ["secret-vault"],
        RequiredToolchains = [new ToolchainSpec("bw", ">=2024.0.0")],
        RequiredToolGrants =
        [
            new ToolCapabilityGrant(ToolCapability.ShellExec, "bw ", "Bash(bw:*)"),
        ],
        StatusProbes =
        [
            new SkillStatusProbe("vault-status", "bw", ["status"]),
        ],
        Files =
        [
            new SkillFileEntry("references/usage.md", IsExecutable: false, referenceSha256, referenceBytes.Length),
        ],
        FileContents = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["references/usage.md"] = referenceBytes,
        },
    };
}

static void DemonstrateOptionalNodePlacement()
{
    BehaviorTreeDefinition placementDemo = Bt.Tree(
        "optional-placement-demo",
        Bt.Sequence(
            id: "root",
            children:
            [
                Bt.Agent("planner", id: "plan", doneCue: "plan.ok"),
                Bt.Agent(
                    "builder",
                    id: "build",
                    doneCue: "build.ok",
                    placement: new NodePlacementSpec
                    {
                        RequiredHostCapabilities = ["gpu", "docker"],
                    }),
                Bt.Gate(
                    "sign-ios",
                    id: "sign",
                    passCue: "sign.ok",
                    placement: new NodePlacementSpec
                    {
                        TargetWorkerId = new WorkerId("mac-studio-01"),
                        StrictTarget = true,
                    }),
            ]));

    BehaviorValidationReport report = BehaviorTreeValidator.Validate(placementDemo);
    if (!report.IsValid)
    {
        throw new InvalidOperationException($"Placement demo flow failed validation ({report.Problems.Count} problem(s)).");
    }

    BehaviorTreeEngine engine = new();
    (BehaviorState s0, IReadOnlyList<BehaviorEffect> planFx) = engine.Start(placementDemo);
    BehaviorStepResult<BehaviorState> s1 = engine.Step(placementDemo, s0, new BehaviorInput("plan.ok"));
    BehaviorStepResult<BehaviorState> s2 = engine.Step(placementDemo, s1.NextState, new BehaviorInput("build.ok"));

    SpawnAgentEffect? planSpawn = planFx.OfType<SpawnAgentEffect>().FirstOrDefault();
    SpawnAgentEffect? buildSpawn = s1.Effects.OfType<SpawnAgentEffect>().FirstOrDefault();
    EvaluateGateEffect? signGate = s2.Effects.OfType<EvaluateGateEffect>().FirstOrDefault();

    Console.WriteLine("Optional node placement demo:");
    Console.WriteLine($"  - {planSpawn?.NodeId}: placement={(planSpawn?.Placement is null ? "none (any capable worker)" : "configured")}");
    Console.WriteLine($"  - {buildSpawn?.NodeId}: requiredCaps=[{string.Join(", ", buildSpawn?.Placement?.RequiredHostCapabilities ?? [])}]");
    Console.WriteLine($"  - {signGate?.NodeId}: target={signGate?.Placement?.TargetWorkerId?.Value}, strict={signGate?.Placement?.StrictTarget}");
}
