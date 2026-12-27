using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace AgentSdk.Architecture.Tests;

public sealed class ArchitectureBoundaryTests
{
    private static readonly ArchUnitNET.Domain.Architecture SdkArchitecture = new ArchLoader()
        .LoadAssemblies(
            typeof(AgentSdk.Abstractions.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Hosting.Processes.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Harness.Acp.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Harness.Antigravity.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Harness.Grok.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Harness.Claude.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Mcp.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Capabilities.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Session.AssemblyAnchor).Assembly,
            typeof(AgentSdk.StageGates.AssemblyAnchor).Assembly,
            typeof(AgentSdk.BehaviorTree.AssemblyAnchor).Assembly,
            typeof(AgentSdk.WorkQueue.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Nats.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Worker.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Serialization.Protobuf.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Extensions.AI.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Extensions.DependencyInjection.AssemblyAnchor).Assembly,
            typeof(AgentSdk.Testing.AssemblyAnchor).Assembly)
        .Build();

    private static readonly string[] Ring0Namespaces =
    [
        "AgentSdk.Abstractions",
        "AgentSdk.Hosting.Processes",
        "AgentSdk.Harness.Acp",
        "AgentSdk.Harness.Antigravity",
        "AgentSdk.Harness.Grok",
        "AgentSdk.Harness.Claude",
    ];

    private static readonly string[] Ring1Namespaces =
    [
        "AgentSdk.Mcp",
        "AgentSdk.Capabilities",
        "AgentSdk.Session",
        "AgentSdk.StageGates",
        "AgentSdk.BehaviorTree",
        "AgentSdk.WorkQueue",
    ];

    private static readonly string[] Ring2Namespaces =
    [
        "AgentSdk.Nats",
        "AgentSdk.Worker",
        "AgentSdk.Serialization.Protobuf",
        "AgentSdk.Extensions.AI",
        "AgentSdk.Extensions.DependencyInjection",
        "AgentSdk.Testing",
    ];

    private static readonly string[] ConcreteHarnessNamespaces =
    [
        "AgentSdk.Harness.Antigravity",
        "AgentSdk.Harness.Grok",
        "AgentSdk.Harness.Claude",
    ];

    [Test]
    public async Task Ring0_Assemblies_Must_Not_Depend_On_Ring1_Or_Ring2()
    {
        IObjectProvider<IType> ring0 = TypesIn(Ring0Namespaces);
        IObjectProvider<IType> forbidden = TypesIn([.. Ring1Namespaces, .. Ring2Namespaces]);

        IArchRule rule = Types().That().Are(ring0).Should().NotDependOnAny(forbidden);
        await AssertRuleAsync(rule).ConfigureAwait(false);
    }

    [Test]
    public async Task Ring1_Assemblies_Must_Not_Depend_On_Ring2_Or_Harnesses()
    {
        IObjectProvider<IType> ring1 = TypesIn(Ring1Namespaces);
        IObjectProvider<IType> forbidden = TypesIn([.. Ring2Namespaces, "AgentSdk.Harness.Acp", .. ConcreteHarnessNamespaces]);

        IArchRule rule = Types().That().Are(ring1).Should().NotDependOnAny(forbidden);
        await AssertRuleAsync(rule).ConfigureAwait(false);
    }

    [Test]
    public async Task Concrete_Harnesses_Must_Not_Depend_On_Each_Other()
    {
        await AssertRuleAsync(
            Types().That().Are(TypesIn("AgentSdk.Harness.Antigravity"))
                .Should().NotDependOnAny(TypesIn("AgentSdk.Harness.Grok", "AgentSdk.Harness.Claude"))).ConfigureAwait(false);

        await AssertRuleAsync(
            Types().That().Are(TypesIn("AgentSdk.Harness.Grok"))
                .Should().NotDependOnAny(TypesIn("AgentSdk.Harness.Antigravity", "AgentSdk.Harness.Claude"))).ConfigureAwait(false);

        await AssertRuleAsync(
            Types().That().Are(TypesIn("AgentSdk.Harness.Claude"))
                .Should().NotDependOnAny(TypesIn("AgentSdk.Harness.Acp", "AgentSdk.Harness.Antigravity", "AgentSdk.Harness.Grok"))).ConfigureAwait(false);
    }

    [Test]
    public async Task BehaviorTree_Must_Stay_Pure_Without_Process_Or_Session_Dependencies()
    {
        IArchRule rule = Types()
            .That().Are(TypesIn("AgentSdk.BehaviorTree"))
            .Should().NotDependOnAny(TypesIn("AgentSdk.Hosting.Processes", "AgentSdk.Session"));

        await AssertRuleAsync(rule).ConfigureAwait(false);
    }

    private static ArchUnitNET.Fluent.Syntax.Elements.Types.GivenTypesConjunction TypesIn(params string[] namespacePrefixes) =>
        Types().That().ResideInNamespaceMatching($"^({string.Join("|", namespacePrefixes.Select(System.Text.RegularExpressions.Regex.Escape))})(\\.|$)");

    private static async Task AssertRuleAsync(IArchRule rule)
    {
        EvaluationResult[] results = rule.Evaluate(SdkArchitecture).Where(static r => !r.Passed).ToArray();
        string message = string.Join(Environment.NewLine, results.Select(static r => r.Description));
        await Assert.That(results).IsEmpty().Because(message);
    }
}
