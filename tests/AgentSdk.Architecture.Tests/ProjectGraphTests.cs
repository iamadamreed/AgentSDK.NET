using System.Xml.Linq;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Architecture.Tests;

public sealed class ProjectGraphTests
{
    private static readonly Dictionary<string, string[]> ExpectedProjectReferences = new(StringComparer.Ordinal)
    {
        ["AgentSdk.Abstractions"] = [],
        ["AgentSdk.Hosting.Processes"] = ["AgentSdk.Abstractions"],
        ["AgentSdk.Harness.Acp"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes"],
        ["AgentSdk.Harness.Antigravity"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Harness.Acp"],
        ["AgentSdk.Harness.Grok"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Harness.Acp"],
        ["AgentSdk.Harness.Claude"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes"],
        ["AgentSdk.Mcp"] = ["AgentSdk.Abstractions"],
        ["AgentSdk.Capabilities"] = ["AgentSdk.Abstractions"],
        ["AgentSdk.Session"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Mcp", "AgentSdk.Capabilities"],
        ["AgentSdk.StageGates"] = ["AgentSdk.Abstractions", "AgentSdk.Capabilities"],
        ["AgentSdk.BehaviorTree"] = ["AgentSdk.Abstractions"],
        ["AgentSdk.WorkQueue"] = ["AgentSdk.Abstractions", "AgentSdk.Capabilities", "AgentSdk.Session"],
        ["AgentSdk.Nats"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Mcp", "AgentSdk.Session", "AgentSdk.Capabilities", "AgentSdk.StageGates", "AgentSdk.WorkQueue", "AgentSdk.BehaviorTree"],
        ["AgentSdk.Worker"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Mcp", "AgentSdk.Capabilities", "AgentSdk.Session", "AgentSdk.StageGates", "AgentSdk.BehaviorTree", "AgentSdk.WorkQueue", "AgentSdk.Nats"],
        ["AgentSdk.Serialization.Protobuf"] = ["AgentSdk.Abstractions"],
        ["AgentSdk.Extensions.AI"] = ["AgentSdk.Abstractions"],
        ["AgentSdk.Extensions.DependencyInjection"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Session", "AgentSdk.Mcp", "AgentSdk.Capabilities", "AgentSdk.StageGates", "AgentSdk.BehaviorTree", "AgentSdk.WorkQueue"],
        ["AgentSdk.Testing"] = ["AgentSdk.Abstractions", "AgentSdk.Hosting.Processes", "AgentSdk.Session"],
    };

    private static readonly string[] CoreRingProjects =
    [
        "AgentSdk.Abstractions",
        "AgentSdk.Hosting.Processes",
        "AgentSdk.Harness.Acp",
        "AgentSdk.Harness.Antigravity",
        "AgentSdk.Harness.Grok",
        "AgentSdk.Harness.Claude",
        "AgentSdk.Mcp",
        "AgentSdk.Capabilities",
        "AgentSdk.Session",
        "AgentSdk.StageGates",
        "AgentSdk.BehaviorTree",
        "AgentSdk.WorkQueue",
    ];

    private static readonly string[] ForbiddenCorePackages =
    [
        "NATS.",
        "Google.Protobuf",
        "Microsoft.Extensions.AI.",
    ];

    private static readonly string[] ForbiddenCoreProjects =
    [
        "AgentSdk.Nats",
        "AgentSdk.Worker",
        "AgentSdk.Serialization.Protobuf",
        "AgentSdk.Extensions.AI",
        "AgentSdk.Testing",
    ];

    [Test]
    public async Task All_Expected_Source_Projects_Exist_With_PublicApi_Tracking_Files()
    {
        string repoRoot = FindRepoRoot();
        string srcDir = Path.Combine(repoRoot, "src");

        string[] actualProjects = Directory.GetDirectories(srcDir)
            .Select(Path.GetFileName)
            .Where(static n => n is not null)
            .Select(static n => n!)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        string[] expectedProjects = ExpectedProjectReferences.Keys
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        await Assert.That(actualProjects).IsEquivalentTo(expectedProjects);

        foreach (string project in expectedProjects)
        {
            string projectDir = Path.Combine(srcDir, project);
            await Assert.That(File.Exists(Path.Combine(projectDir, $"{project}.csproj"))).IsTrue();
            await Assert.That(File.Exists(Path.Combine(projectDir, "PublicAPI.Shipped.txt"))).IsTrue();
            await Assert.That(File.Exists(Path.Combine(projectDir, "PublicAPI.Unshipped.txt"))).IsTrue();
        }
    }

    [Test]
    public async Task Abstractions_Has_Zero_Project_And_Package_References()
    {
        XDocument doc = LoadCsproj("AgentSdk.Abstractions");
        string[] projectRefs = ReadProjectReferences(doc);
        string[] packageRefs = ReadPackageReferences(doc);

        await Assert.That(projectRefs).IsEmpty();
        await Assert.That(packageRefs).IsEmpty();
    }

    [Test]
    public async Task Ring0_And_Ring1_Never_Reference_Optional_Feature_Packages_Or_Projects()
    {
        foreach (string project in CoreRingProjects)
        {
            XDocument doc = LoadCsproj(project);
            string[] packageRefs = ReadPackageReferences(doc);
            string[] projectRefs = ReadProjectReferences(doc);

            foreach (string pkg in packageRefs)
            {
                bool forbidden = ForbiddenCorePackages.Any(prefix => pkg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                await Assert.That(forbidden).IsFalse()
                    .Because($"{project} must not reference forbidden package '{pkg}'.");
            }

            foreach (string proj in projectRefs)
            {
                await Assert.That(ForbiddenCoreProjects.Contains(proj, StringComparer.Ordinal)).IsFalse()
                    .Because($"{project} must not reference optional Ring 2 project '{proj}'.");
            }
        }
    }

    [Test]
    public async Task Nats_And_Worker_Never_Reference_Concrete_Harness_Projects()
    {
        string[] forbiddenHarnesses =
        [
            "AgentSdk.Harness.Claude",
            "AgentSdk.Harness.Antigravity",
            "AgentSdk.Harness.Grok",
        ];

        foreach (string project in new[] { "AgentSdk.Nats", "AgentSdk.Worker" })
        {
            string[] projectRefs = ReadProjectReferences(LoadCsproj(project));
            foreach (string harness in forbiddenHarnesses)
            {
                await Assert.That(projectRefs.Contains(harness, StringComparer.Ordinal)).IsFalse()
                    .Because($"{project} must stay decoupled from concrete harness '{harness}'.");
            }
        }
    }

    [Test]
    public async Task Exact_Project_Reference_Graph_Matches_Architecture_Matrix_And_Is_Acyclic()
    {
        Dictionary<string, string[]> actualGraph = new(StringComparer.Ordinal);
        foreach ((string project, string[] expectedRefs) in ExpectedProjectReferences)
        {
            string[] actualRefs = ReadProjectReferences(LoadCsproj(project));
            actualGraph[project] = actualRefs;

            await Assert.That(actualRefs.OrderBy(static x => x, StringComparer.Ordinal).ToArray())
                .IsEquivalentTo(expectedRefs.OrderBy(static x => x, StringComparer.Ordinal).ToArray())
                .Because($"ProjectReference set for {project} drifted from docs/02-architecture-and-layers.md.");
        }

        // DFS cycle check
        HashSet<string> visited = new(StringComparer.Ordinal);
        HashSet<string> stack = new(StringComparer.Ordinal);
        foreach (string node in actualGraph.Keys)
        {
            await Assert.That(HasCycle(node, actualGraph, visited, stack)).IsFalse()
                .Because($"Cycle detected starting at {node}.");
        }
    }

    private static bool HasCycle(
        string node,
        Dictionary<string, string[]> graph,
        HashSet<string> visited,
        HashSet<string> stack)
    {
        if (stack.Contains(node))
        {
            return true;
        }

        if (!visited.Add(node))
        {
            return false;
        }

        stack.Add(node);
        foreach (string dep in graph[node])
        {
            if (HasCycle(dep, graph, visited, stack))
            {
                return true;
            }
        }

        stack.Remove(node);
        return false;
    }

    private static XDocument LoadCsproj(string projectName)
    {
        string path = Path.Combine(FindRepoRoot(), "src", projectName, $"{projectName}.csproj");
        return XDocument.Load(path);
    }

    private static string[] ReadProjectReferences(XDocument doc) =>
        doc.Descendants("ProjectReference")
            .Where(static e => !string.Equals((string?)e.Attribute("ReferenceOutputAssembly"), "false", StringComparison.OrdinalIgnoreCase))
            .Select(static e => (string?)e.Attribute("Include"))
            .Where(static s => !string.IsNullOrEmpty(s))
            .Select(static s => Path.GetFileNameWithoutExtension(s!.Replace('\\', '/')))
            .ToArray();

    private static string[] ReadPackageReferences(XDocument doc) =>
        doc.Descendants("PackageReference")
            .Select(static e => (string?)e.Attribute("Include"))
            .Where(static s => !string.IsNullOrEmpty(s))
            .Select(static s => s!)
            .ToArray();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentSDK.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate AgentSDK.slnx from test output directory.");
    }
}
