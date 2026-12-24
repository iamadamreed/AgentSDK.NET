using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using AgentSdk.Statechart;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class ReferenceTemplatesValidationTests
{
    private static readonly string[] ExpectedAgentFiles =
    [
        "planner-agent.md",
        "dotnet-expert.md",
        "pr-reviewer.md",
        "security-auditor.md",
    ];

    private static readonly string[] ReadOnlyAgentSlugs =
    [
        "planner-agent",
        "pr-reviewer",
        "security-auditor",
    ];

    private static readonly AgentProviderId[] AllProviders =
    [
        AgentProviderId.Claude,
        AgentProviderId.Antigravity,
        AgentProviderId.Grok,
    ];

    private static readonly string[] TemplateAppSettingsPaths =
    [
        Path.Combine("templates", "chat-gateway-mcp-bridge", "appsettings.example.json"),
        Path.Combine("templates", "issue-to-pr-factory", "appsettings.example.json"),
    ];

    private static readonly string[] TemplateSamplePaths =
    [
        Path.Combine("templates", "chat-gateway-mcp-bridge", "ChatGatewayBridgeSample.cs"),
        Path.Combine("templates", "issue-to-pr-factory", "IssueToPrFactorySample.cs"),
    ];

    private const string ValidPlanJson = """
        {
          "summary": "Add retry backoff support to worker dispatcher",
          "risk": "low",
          "tasks": [
            {
              "id": "T1",
              "title": "Add exponential backoff configuration",
              "files": [
                "src/Worker/Dispatcher.cs"
              ]
            }
          ]
        }
        """;

    [Test]
    public async Task IssueToPrAgents_Import_And_Compile_Across_All_Providers()
    {
        string repoRoot = LocateRepoRoot();
        string agentsDir = Path.Combine(repoRoot, "templates", "issue-to-pr-factory", "agents");
        ToolPolicyCompiler compiler = new();

        foreach (string fileName in ExpectedAgentFiles)
        {
            string filePath = Path.Combine(agentsDir, fileName);
            await Assert.That(File.Exists(filePath)).IsTrue();

            AgentPackage agent = ClaudeMarkdownImporter.ImportAgentFile(filePath);
            string expectedSlug = Path.GetFileNameWithoutExtension(fileName);
            await Assert.That(agent.Slug).IsEqualTo(expectedSlug);
            await Assert.That(agent.Description).IsNotEmpty();
            await Assert.That(agent.SystemPrompt).IsNotEmpty();

            await VerifyAgentAcrossProvidersAsync(compiler, agent).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task DotnetExpert_Declares_Dotnet_10_Toolchain_Requirement()
    {
        string repoRoot = LocateRepoRoot();
        string filePath = Path.Combine(repoRoot, "templates", "issue-to-pr-factory", "agents", "dotnet-expert.md");

        AgentPackage agent = ClaudeMarkdownImporter.ImportAgentFile(filePath);
        ToolchainSpec? dotnetToolchain = agent.RequiredToolchains.FirstOrDefault(
            static t => string.Equals(t.Name, "dotnet", StringComparison.Ordinal));

        await Assert.That(dotnetToolchain).IsNotNull();
        await Assert.That(dotnetToolchain!.VersionRange).IsEqualTo(">=10.0.0");
    }

    [Test]
    public async Task PlanSchema_Valid_PlanJson_Passes_ArtifactSchemaStageGate()
    {
        string repoRoot = LocateRepoRoot();
        ArtifactSchemaStageGate gate = CreatePlanSchemaGate(repoRoot);
        InMemoryArtifactStore store = new();
        const string scope = "ref-template-valid-plan";

        await store.WriteAsync(scope, "PLAN.json", "application/json", ValidPlanJson).ConfigureAwait(false);
        StageGateContext context = new()
        {
            WorkingDirectory = repoRoot,
            ArtifactStore = store,
            ArtifactScope = scope,
        };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.Passed);
        await Assert.That(verdict.Findings.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("extra-property")]
    [Arguments("invalid-risk-enum")]
    [Arguments("short-summary")]
    public async Task PlanSchema_Invalid_PlanJson_Fails_Retryable(string caseName)
    {
        string repoRoot = LocateRepoRoot();
        ArtifactSchemaStageGate gate = CreatePlanSchemaGate(repoRoot);
        InMemoryArtifactStore store = new();
        string scope = string.Concat("ref-template-invalid-", caseName);
        string payload = GetInvalidPlanPayload(caseName);

        await store.WriteAsync(scope, "PLAN.json", "application/json", payload).ConfigureAwait(false);
        StageGateContext context = new()
        {
            WorkingDirectory = repoRoot,
            ArtifactStore = store,
            ArtifactScope = scope,
        };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task IssueToPrMachine_Passes_StatechartPathChecker()
    {
        MachineDefinition machine = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartPathChecker checker = new();

        PathCheckReport report = checker.Check(machine);
        await Assert.That(report.IsValid).IsTrue();
        await Assert.That(report.Violations.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Template_AppSettings_Parse_Cleanly_And_Samples_Are_NonEmpty()
    {
        string repoRoot = LocateRepoRoot();

        foreach (string relativePath in TemplateAppSettingsPaths)
        {
            string fullPath = Path.Combine(repoRoot, relativePath);
            await Assert.That(File.Exists(fullPath)).IsTrue();

            string json = await File.ReadAllTextAsync(fullPath, Encoding.UTF8).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);
            await Assert.That(document.RootElement.ValueKind).IsEqualTo(JsonValueKind.Object);
        }

        foreach (string relativePath in TemplateSamplePaths)
        {
            string fullPath = Path.Combine(repoRoot, relativePath);
            await Assert.That(File.Exists(fullPath)).IsTrue();

            FileInfo info = new(fullPath);
            await Assert.That(info.Length).IsGreaterThan(0);
        }
    }

    private static async Task VerifyAgentAcrossProvidersAsync(ToolPolicyCompiler compiler, AgentPackage agent)
    {
        bool isReadOnly = ReadOnlyAgentSlugs.Contains(agent.Slug, StringComparer.Ordinal);
        if (isReadOnly)
        {
            await Assert.That(agent.Tools.Allowed).DoesNotContain(ToolCapability.FileWrite);
        }

        foreach (AgentProviderId provider in AllProviders)
        {
            CompiledLaunchToolPolicy compiled = compiler.Compile(provider, agent.Tools);
            await Assert.That(compiled.AllowedTools.Count).IsGreaterThan(0);

            if (isReadOnly)
            {
                await Assert.That(compiled.DisallowedTools.Count).IsGreaterThan(0);
                bool allowsFileWrite = compiled.AllowedTools.Any(
                    tool => compiler.MapToCapability(compiler.MapRawToolName(provider, tool)) == ToolCapability.FileWrite);
                await Assert.That(allowsFileWrite).IsFalse();
            }
        }
    }

    private static ArtifactSchemaStageGate CreatePlanSchemaGate(string repoRoot)
    {
        string schemaPath = Path.Combine(repoRoot, "templates", "issue-to-pr-factory", "schemas", "plan.schema.json");
        string schemaJson = File.ReadAllText(schemaPath, Encoding.UTF8);
        ArtifactSchemaRule rule = new()
        {
            ArtifactName = "PLAN.json",
            Required = true,
            JsonSchema = schemaJson,
        };

        return new ArtifactSchemaStageGate("plan-schema", [rule]);
    }

    private static string GetInvalidPlanPayload(string caseName) => caseName switch
    {
        "extra-property" => """
            {
              "summary": "Add retry backoff support to worker dispatcher",
              "risk": "low",
              "tasks": [
                {
                  "id": "T1",
                  "title": "Add exponential backoff configuration",
                  "files": ["src/Worker/Dispatcher.cs"]
                }
              ],
              "unexpected": true
            }
            """,
        "invalid-risk-enum" => """
            {
              "summary": "Add retry backoff support to worker dispatcher",
              "risk": "critical",
              "tasks": [
                {
                  "id": "T1",
                  "title": "Add exponential backoff configuration",
                  "files": ["src/Worker/Dispatcher.cs"]
                }
              ]
            }
            """,
        "short-summary" => """
            {
              "summary": "fix",
              "risk": "medium",
              "tasks": [
                {
                  "id": "T1",
                  "title": "Add exponential backoff configuration",
                  "files": ["src/Worker/Dispatcher.cs"]
                }
              ]
            }
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(caseName), caseName, "Unknown invalid plan test case."),
    };

    private static string LocateRepoRoot()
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
