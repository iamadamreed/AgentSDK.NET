using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AgentSdk.BehaviorTree.SourceGenerator;

/// <summary>
/// Incremental Roslyn source generator for <c>[GeneratedBehaviorTree]</c> and <c>[BehaviorLeafHandler]</c>.
/// Emits verified, zero-allocation bitmask struct reducers for bounded genomes and delegates
/// arbitrary CEL-guarded or &gt;64-leaf genomes to <c>BehaviorTreeEngine</c>.
/// </summary>
[Generator]
public sealed class BehaviorTreeSourceGenerator : IIncrementalGenerator
{
    private const string GeneratedTreeAttrName = "AgentSdk.BehaviorTree.GeneratedBehaviorTreeAttribute";
    private const string LeafHandlerAttrName = "AgentSdk.BehaviorTree.BehaviorLeafHandlerAttribute";
    private const string GeneratorVersion = "1.0.0";

    private static readonly DiagnosticDescriptor s_loadError = new(
        "AGBT000",
        "Behavior Tree definition load error",
        "{0}",
        "AgentSdk.BehaviorTree",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_leafHandlerError = new(
        "AGBT011",
        "Behavior Tree leaf handler error",
        "{0}",
        "AgentSdk.BehaviorTree",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly Dictionary<string, DiagnosticDescriptor> s_validationDescriptors = CreateValidationDescriptors();

    private static Dictionary<string, DiagnosticDescriptor> CreateValidationDescriptors()
    {
        Dictionary<string, DiagnosticDescriptor> map = new(StringComparer.Ordinal);
        (string Code, string Title)[] entries =
        [
            ("AGBT001", "Behavior Tree shape error"),
            ("AGBT002", "Behavior Tree unknown node reference"),
            ("AGBT003", "Behavior Tree synchronous cycle"),
            ("AGBT004", "Behavior Tree unbounded loop"),
            ("AGBT005", "Behavior Tree undeclared counter"),
            ("AGBT006", "Behavior Tree silent stall"),
            ("AGBT007", "Behavior Tree gate requirement violation"),
            ("AGBT008", "Behavior Tree parallel mutation race"),
            ("AGBT009", "Behavior Tree invalid guard expression"),
            ("AGBT010", "Behavior Tree step bound exceeded"),
            ("AGBT012", "Behavior Tree invalid node placement"),
        ];

        foreach ((string code, string title) in entries)
        {
            map[code] = new DiagnosticDescriptor(
                code,
                title,
                "{0}",
                "AgentSdk.BehaviorTree",
                DiagnosticSeverity.Error,
                isEnabledByDefault: true);
        }

        return map;
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Pipeline 1: [GeneratedBehaviorTree("...")]
        IncrementalValuesProvider<FlowTargetInfo?> treeTargets = context.SyntaxProvider.ForAttributeWithMetadataName(
            GeneratedTreeAttrName,
            predicate: static (node, _) => node is TypeDeclarationSyntax,
            transform: static (ctx, _) => ExtractFlowTarget(ctx));

        IncrementalValueProvider<ImmutableArray<AdditionalFlowFile>> flowFiles = context.AdditionalTextsProvider
            .Where(static text => text.Path.EndsWith(".flow.json", StringComparison.OrdinalIgnoreCase))
            .Select(static (text, ct) => new AdditionalFlowFile(text.Path, text.GetText(ct)?.ToString()))
            .Collect();

        context.RegisterSourceOutput(
            treeTargets.Combine(flowFiles),
            static (spc, pair) => EmitFlowTarget(spc, pair.Left, pair.Right));

        // Pipeline 2: [BehaviorLeafHandler("payload.type")]
        IncrementalValuesProvider<LeafHandlerInfo?> leafHandlers = context.SyntaxProvider.ForAttributeWithMetadataName(
            LeafHandlerAttrName,
            predicate: static (node, _) => node is MethodDeclarationSyntax,
            transform: static (ctx, _) => ExtractLeafHandler(ctx));

        context.RegisterSourceOutput(
            leafHandlers.Collect(),
            static (spc, handlers) => EmitLeafHandlers(spc, handlers));
    }

    // ---- Pipeline 1 extraction ----

    private static FlowTargetInfo? ExtractFlowTarget(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetNode is not TypeDeclarationSyntax typeSyntax ||
            context.TargetSymbol is not INamedTypeSymbol typeSymbol)
        {
            return null;
        }

        AttributeData? attr = null;
        foreach (AttributeData a in context.Attributes)
        {
            if (string.Equals(a.AttributeClass?.ToDisplayString(), GeneratedTreeAttrName, StringComparison.Ordinal))
            {
                attr = a;
                break;
            }
        }

        if (attr is null)
        {
            return null;
        }

        string? jsonOrPath = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s
            ? s
            : null;

        Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? typeSyntax.Identifier.GetLocation();
        bool isPartial = typeSyntax.Modifiers.Any(SyntaxKind.PartialKeyword);
        string? ns = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : typeSymbol.ContainingNamespace.ToDisplayString();

        List<ContainingTypeSpec> parents = new();
        for (INamedTypeSymbol? parent = typeSymbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            parents.Add(new ContainingTypeSpec(
                parent.Name,
                GetTypeKeyword(parent),
                IsTypePartial(parent)));
        }

        parents.Reverse();

        return new FlowTargetInfo(
            HintName: BuildHintName(typeSymbol),
            Namespace: ns,
            ContainingTypes: parents.ToImmutableArray(),
            TypeName: typeSymbol.Name,
            TypeKeyword: GetTypeKeyword(typeSymbol),
            Accessibility: GetAccessibilityKeyword(typeSymbol.DeclaredAccessibility),
            IsPartial: isPartial,
            JsonOrPath: jsonOrPath,
            Location: attrLocation);
    }

    private static void EmitFlowTarget(
        SourceProductionContext spc,
        FlowTargetInfo? target,
        ImmutableArray<AdditionalFlowFile> flowFiles)
    {
        if (target is null)
        {
            return;
        }

        if (!target.IsPartial)
        {
            spc.ReportDiagnostic(Diagnostic.Create(
                s_loadError,
                target.Location,
                $"Type '{target.TypeName}' marked with [GeneratedBehaviorTree] must be declared partial."));
            return;
        }

        foreach (ContainingTypeSpec parent in target.ContainingTypes)
        {
            if (!parent.IsPartial)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    s_loadError,
                    target.Location,
                    $"Containing type '{parent.Name}' of '{target.TypeName}' must be declared partial."));
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(target.JsonOrPath))
        {
            spc.ReportDiagnostic(Diagnostic.Create(
                s_loadError,
                target.Location,
                $"[GeneratedBehaviorTree] on '{target.TypeName}' requires inline JSON or a .flow.json path suffix."));
            return;
        }

        string rawArg = target.JsonOrPath!;
        string json;
        if (rawArg.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            json = rawArg;
        }
        else
        {
            string normalizedSuffix = rawArg.Replace('\\', '/').TrimStart('/');
            List<AdditionalFlowFile> matches = new();
            foreach (AdditionalFlowFile f in flowFiles)
            {
                string normPath = f.Path.Replace('\\', '/');
                if (normPath.EndsWith(normalizedSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(f);
                }
            }

            if (matches.Count == 0)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    s_loadError,
                    target.Location,
                    $"Could not find AdditionalFiles .flow.json matching '{rawArg}'."));
                return;
            }

            if (matches.Count > 1)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    s_loadError,
                    target.Location,
                    $"Multiple AdditionalFiles .flow.json entries match '{rawArg}'. Use a more specific suffix."));
                return;
            }

            if (matches[0].Content is null)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    s_loadError,
                    target.Location,
                    $"Could not read contents of '{matches[0].Path}'."));
                return;
            }

            json = matches[0].Content!;
        }

        BehaviorTreeDefinition definition;
        try
        {
            definition = SimpleFlowJsonParser.Parse(json);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            spc.ReportDiagnostic(Diagnostic.Create(
                s_loadError,
                target.Location,
                $"Failed to parse Behavior Tree JSON: {ex.Message}"));
            return;
        }

        IReadOnlyList<FlowProblem> problems = GeneratorFlowValidator.Validate(definition);
        if (problems.Count > 0)
        {
            foreach (FlowProblem problem in problems)
            {
                DiagnosticDescriptor descriptor = s_validationDescriptors.TryGetValue(problem.Code, out DiagnosticDescriptor? d)
                    ? d
                    : s_loadError;
                spc.ReportDiagnostic(Diagnostic.Create(
                    descriptor,
                    target.Location,
                    $"[{problem.Path}] {problem.Message}"));
            }

            return;
        }

        string flowHash = SimpleFlowJsonParser.ComputeCanonicalHash(definition);
        string blueprint = GeneratorBlueprintRenderer.Render(definition);

        LoweredTree? lowered = TryLowerToBitmask(definition);
        string source = lowered is not null
            ? EmitBitmaskFlow(target, definition, json, flowHash, blueprint, lowered)
            : EmitEngineDelegatingFlow(target, definition, json, flowHash, blueprint);

        spc.AddSource($"{target.HintName}.BehaviorTree.g.cs", SourceText.From(source, Encoding.UTF8));
    }

    // ---- Pipeline 1 IR lowering (zero-alloc bitmask mode) ----

    private static LoweredTree? TryLowerToBitmask(BehaviorTreeDefinition def)
    {
        LoweredTree tree = new(def);

        // Separate root reflexes from primary body
        BehaviorNode primaryRoot = def.Root;
        if (def.Root is SelectNode rootSelect)
        {
            int firstNonRule = 0;
            while (firstNonRule < rootSelect.Children.Count &&
                   rootSelect.Children[firstNonRule].InlineNode is RuleNode reflexRule)
            {
                if (reflexRule.Spends is { Count: > 0 })
                {
                    return null;
                }

                tree.RootReflexes.Add(LowerRule(tree, reflexRule, ownerNodeIdx: -1));
                firstNonRule++;
            }

            if (firstNonRule == 0)
            {
                primaryRoot = rootSelect;
            }
            else if (firstNonRule == rootSelect.Children.Count - 1)
            {
                BehaviorChild only = rootSelect.Children[firstNonRule];
                if (only.IsRef && def.Nodes.TryGetValue(only.RefName!, out BehaviorNode? refNode))
                {
                    primaryRoot = refNode;
                }
                else if (only.InlineNode is not null)
                {
                    primaryRoot = only.InlineNode;
                }
                else
                {
                    return null;
                }
            }
            else
            {
                List<BehaviorChild> rest = new();
                for (int i = firstNonRule; i < rootSelect.Children.Count; i++)
                {
                    rest.Add(rootSelect.Children[i]);
                }

                primaryRoot = new SelectNode
                {
                    Id = rootSelect.Id,
                    Doc = rootSelect.Doc,
                    Counts = rootSelect.Counts,
                    Children = rest,
                };
            }
        }

        // Pre-seed built-in reflex cues so CueId enum always contains them
        tree.RegisterCue("PARK");
        tree.RegisterCue("RESUME");
        tree.RegisterCue("ABORT");
        tree.RegisterCue("ESCALATE");
        tree.RegisterCue("CLOCK");

        HashSet<string> visiting = new(StringComparer.Ordinal);
        int? rootIdx = LowerNode(tree, primaryRoot, parentIdx: -1, childPos: 0, visiting, "root", activeCounts: new Dictionary<string, int>(StringComparer.Ordinal));
        if (!rootIdx.HasValue)
        {
            return null;
        }

        tree.RootNodeIdx = rootIdx.Value;

        // Collect all named nodes referenced by any NextTarget jump (Then, OnFail, Otherwise, Exhausted)
        HashSet<string> jumpTargets = new(StringComparer.Ordinal);
        CollectJumpTargets(def, jumpTargets);

        // Iteratively lower jump targets (in case a jump target itself jumps to another named node)
        Queue<string> queue = new(jumpTargets);
        while (queue.Count > 0)
        {
            string name = queue.Dequeue();
            if (tree.JumpTargetNodes.ContainsKey(name))
            {
                continue;
            }

            if (!def.Nodes.TryGetValue(name, out BehaviorNode? node))
            {
                return null;
            }

            int? idx = LowerNode(tree, node, parentIdx: -1, childPos: 0, new HashSet<string>(StringComparer.Ordinal), name, new Dictionary<string, int>(StringComparer.Ordinal));
            if (!idx.HasValue)
            {
                return null;
            }

            tree.JumpTargetNodes[name] = idx.Value;
        }

        // Compute leaf bitmasks bottom-up
        ComputeLeafMasks(tree, tree.RootNodeIdx);
        foreach (int jt in tree.JumpTargetNodes.Values)
        {
            ComputeLeafMasks(tree, jt);
        }

        // Enforce 64-bit fast-path limits
        if (tree.Leaves.Count > 64 ||
            tree.Gates.Count > 64 ||
            tree.Artifacts.Count > 64 ||
            tree.CountSlots.Count > 64 ||
            tree.OnceCount > 64)
        {
            return null;
        }

        // Verify every lowered rule guard resolves cleanly against finalized tables.
        foreach (LoweredRule reflex in tree.RootReflexes)
        {
            if (!CanFinalizeRuleGuard(tree, reflex, owner: null))
            {
                return null;
            }
        }

        foreach (LoweredNode node in tree.Nodes)
        {
            foreach (LoweredRule branch in node.AwaitRules)
            {
                if (!CanFinalizeRuleGuard(tree, branch, node))
                {
                    return null;
                }
            }
        }

        return tree;
    }

    private static bool CanFinalizeRuleGuard(LoweredTree tree, LoweredRule lr, LoweredNode? owner)
    {
        if (string.IsNullOrWhiteSpace(lr.Rule.Guard))
        {
            return true;
        }

        string? lowered = GeneratorGuardLowerer.TryLower(
            lr.Rule.Guard!,
            tree.GetGateIndex,
            tree.GetArtifactIndex,
            countName => ResolveCountSlot(tree, owner, countName));
        if (lowered is null)
        {
            return false;
        }

        lr.LoweredGuard = lowered;
        return true;
    }

    private static int? ResolveCountSlot(LoweredTree tree, LoweredNode? owner, string countName)
    {
        if (owner is not null)
        {
            return owner.VisibleCounts.TryGetValue(countName, out int slotIdx) ? slotIdx : -1;
        }

        int found = -1;
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            if (string.Equals(tree.CountSlots[i].Name, countName, StringComparison.Ordinal))
            {
                if (found >= 0)
                {
                    // Ambiguous count name across multiple scopes; delegate to engine for exact parity.
                    return null;
                }

                found = tree.CountSlots[i].SlotIndex;
            }
        }

        return found;
    }

    private static string WithCoreTail(LoweredTree tree, string artifactsExpr = "state.PresentArtifacts") =>
        tree.HasArtifacts ? $", {artifactsExpr}" : string.Empty;

    private static int? LowerNode(
        LoweredTree tree,
        BehaviorNode node,
        int parentIdx,
        int childPos,
        HashSet<string> visiting,
        string address,
        Dictionary<string, int> activeCounts)
    {
        int idx = tree.Nodes.Count;
        LoweredNode ln = new(idx, node, parentIdx, childPos, address);
        tree.Nodes.Add(ln);

        // Register declared counts for this node scope
        Dictionary<string, int> childCounts = activeCounts;
        if (node.Counts is { Count: > 0 } counts)
        {
            childCounts = new Dictionary<string, int>(activeCounts, StringComparer.Ordinal);
            foreach (KeyValuePair<string, BehaviorCountSpec> kvp in counts)
            {
                int slotIdx = tree.CountSlots.Count;
                tree.CountSlots.Add(new LoweredCountSlot(slotIdx, kvp.Key, kvp.Value.Cap, kvp.Value.Scope, kvp.Value.Exhausted, kvp.Value.ExhaustedReason, idx));
                childCounts[kvp.Key] = slotIdx;
                if (kvp.Value.Scope == CountScope.Node)
                {
                    ln.NodeScopedCountSlots.Add(slotIdx);
                }
            }
        }

        ln.VisibleCounts = childCounts;

        switch (node)
        {
            case SelectNode select:
                for (int i = 0; i < select.Children.Count; i++)
                {
                    BehaviorChild child = select.Children[i];
                    if (child.InlineNode is RuleNode)
                    {
                        // Inline rule inside non-root select acts as a local reflex on this subtree;
                        // fall back to engine if nested select contains rules for exact parity.
                        return null;
                    }

                    int? cIdx = LowerChild(tree, child, idx, i, visiting, $"{address}/{i}", childCounts);
                    if (!cIdx.HasValue)
                    {
                        return null;
                    }

                    ln.ChildIndices.Add(cIdx.Value);
                }

                break;

            case FallbackNode fallback:
                for (int i = 0; i < fallback.Children.Count; i++)
                {
                    int? cIdx = LowerChild(tree, fallback.Children[i], idx, i, visiting, $"{address}/{i}", childCounts);
                    if (!cIdx.HasValue)
                    {
                        return null;
                    }

                    ln.ChildIndices.Add(cIdx.Value);
                }

                break;

            case SequenceNode sequence:
                for (int i = 0; i < sequence.Children.Count; i++)
                {
                    int? cIdx = LowerChild(tree, sequence.Children[i], idx, i, visiting, $"{address}/{i}", childCounts);
                    if (!cIdx.HasValue)
                    {
                        return null;
                    }

                    ln.ChildIndices.Add(cIdx.Value);
                }

                break;

            case ParallelNode parallel:
                ln.ParallelSlot = tree.ParallelSlots.Count;
                tree.ParallelSlots.Add(new LoweredParallelSlot(ln.ParallelSlot, parallel.Join, parallel.Quorum, parallel.Children.Count));
                for (int i = 0; i < parallel.Children.Count; i++)
                {
                    int? cIdx = LowerChild(tree, parallel.Children[i], idx, i, visiting, $"{address}/{i}", childCounts);
                    if (!cIdx.HasValue)
                    {
                        return null;
                    }

                    ln.ChildIndices.Add(cIdx.Value);
                }

                break;

            case AgentNode agent:
                ln.LeafIndex = tree.Leaves.Count;
                tree.Leaves.Add(ln);
                tree.RegisterCue(agent.DoneCue);
                if (!string.IsNullOrWhiteSpace(agent.FailCue))
                {
                    tree.RegisterCue(agent.FailCue!);
                }

                RegisterGates(tree, agent.RequiresGates);
                RegisterArtifacts(tree, agent.ProducesArtifacts);
                break;

            case GateNode gate:
                ln.LeafIndex = tree.Leaves.Count;
                tree.Leaves.Add(ln);
                tree.RegisterGate(gate.GateName);
                tree.RegisterCue(gate.PassCue);
                tree.RegisterCue(gate.FailCue);
                RegisterGates(tree, gate.RequiresGates);
                break;

            case AwaitNode awaitNode:
                ln.LeafIndex = tree.Leaves.Count;
                tree.Leaves.Add(ln);
                RegisterGates(tree, awaitNode.RequiresGates);
                foreach (RuleNode branch in awaitNode.Branches)
                {
                    LoweredRule lr = LowerRule(tree, branch, idx);
                    ln.AwaitRules.Add(lr);
                    if (lr.OnceBit >= 0 && branch.Once == OnceScope.Node)
                    {
                        ln.NodeScopedOnceBits.Add(lr.OnceBit);
                    }
                }

                break;

            case UseNode use:
                if (!tree.Definition.Nodes.TryGetValue(use.Target, out BehaviorNode? targetNode))
                {
                    return null;
                }

                if (!visiting.Add(use.Target))
                {
                    return null;
                }

                int? useChild = LowerNode(tree, targetNode, idx, 0, visiting, $"{use.Target} @ {address}", childCounts);
                visiting.Remove(use.Target);
                if (!useChild.HasValue)
                {
                    return null;
                }

                ln.ChildIndices.Add(useChild.Value);
                break;

            case DirectiveNode directive:
                RegisterGates(tree, directive.MarkGatePassed is null ? null : new[] { directive.MarkGatePassed });
                break;

            case RuleNode:
                return null;
        }

        return idx;
    }

    private static int? LowerChild(
        LoweredTree tree,
        BehaviorChild child,
        int parentIdx,
        int childPos,
        HashSet<string> visiting,
        string address,
        Dictionary<string, int> activeCounts)
    {
        if (child.IsRef && child.RefName is not null)
        {
            if (!tree.Definition.Nodes.TryGetValue(child.RefName, out BehaviorNode? refNode))
            {
                return null;
            }

            if (!visiting.Add(child.RefName))
            {
                return null;
            }

            int? idx = LowerNode(tree, refNode, parentIdx, childPos, visiting, $"{child.RefName} @ {address}", activeCounts);
            visiting.Remove(child.RefName);
            return idx;
        }

        return child.InlineNode is not null
            ? LowerNode(tree, child.InlineNode, parentIdx, childPos, visiting, address, activeCounts)
            : null;
    }

    private static LoweredRule LowerRule(LoweredTree tree, RuleNode rule, int ownerNodeIdx)
    {
        int[] cueIds = new int[rule.When.Values.Count];
        for (int i = 0; i < rule.When.Values.Count; i++)
        {
            cueIds[i] = tree.RegisterCue(rule.When.Values[i]);
        }

        RegisterGates(tree, rule.RequiresGates);
        if (!string.IsNullOrWhiteSpace(rule.MarkGatePassed))
        {
            tree.RegisterGate(rule.MarkGatePassed!);
        }

        if (!string.IsNullOrWhiteSpace(rule.RequiredArtifact))
        {
            tree.RegisterArtifact(rule.RequiredArtifact!);
        }

        if (!string.IsNullOrWhiteSpace(rule.Guard))
        {
            RegisterArtifacts(tree, GeneratorGuardLowerer.ExtractReferencedArtifacts(rule.Guard));
        }

        int onceBit = -1;
        if (rule.Once != OnceScope.None)
        {
            onceBit = tree.OnceCount++;
        }

        return new LoweredRule(rule, ownerNodeIdx, cueIds, onceBit);
    }

    private static void RegisterGates(LoweredTree tree, IReadOnlyList<string>? gates)
    {
        if (gates is null)
        {
            return;
        }

        for (int i = 0; i < gates.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(gates[i]))
            {
                tree.RegisterGate(gates[i]);
            }
        }
    }

    private static void RegisterArtifacts(LoweredTree tree, IReadOnlyList<string>? artifacts)
    {
        if (artifacts is null)
        {
            return;
        }

        for (int i = 0; i < artifacts.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(artifacts[i]))
            {
                tree.RegisterArtifact(artifacts[i]);
            }
        }
    }

    private static void CollectJumpTargets(BehaviorTreeDefinition def, HashSet<string> targets)
    {
        CollectFromNode(def.Root, targets);
        foreach (BehaviorNode node in def.Nodes.Values)
        {
            CollectFromNode(node, targets);
        }
    }

    private static void CollectFromNode(BehaviorNode node, HashSet<string> targets)
    {
        if (node.Counts is not null)
        {
            foreach (BehaviorCountSpec spec in node.Counts.Values)
            {
                AddTarget(spec.Exhausted, targets);
            }
        }

        switch (node)
        {
            case SelectNode s:
                foreach (BehaviorChild c in s.Children)
                {
                    if (c.InlineNode is not null)
                    {
                        CollectFromNode(c.InlineNode, targets);
                    }
                }

                break;
            case FallbackNode f:
                AddTarget(f.Otherwise, targets);
                foreach (BehaviorChild c in f.Children)
                {
                    if (c.InlineNode is not null)
                    {
                        CollectFromNode(c.InlineNode, targets);
                    }
                }

                break;
            case SequenceNode seq:
                AddTarget(seq.OnFail, targets);
                foreach (BehaviorChild c in seq.Children)
                {
                    if (c.InlineNode is not null)
                    {
                        CollectFromNode(c.InlineNode, targets);
                    }
                }

                break;
            case ParallelNode p:
                AddTarget(p.OnFail, targets);
                foreach (BehaviorChild c in p.Children)
                {
                    if (c.InlineNode is not null)
                    {
                        CollectFromNode(c.InlineNode, targets);
                    }
                }

                break;
            case AgentNode a:
                AddTarget(a.OnFail, targets);
                break;
            case GateNode g:
                AddTarget(g.OnFail, targets);
                break;
            case AwaitNode aw:
                AddTarget(aw.Otherwise, targets);
                foreach (RuleNode r in aw.Branches)
                {
                    CollectFromNode(r, targets);
                }

                break;
            case RuleNode r:
                AddTarget(r.Then, targets);
                break;
            case DirectiveNode d:
                AddTarget(d.Then, targets);
                break;
        }
    }

    private static void AddTarget(NextTarget? target, HashSet<string> targets)
    {
        if (target is { IsNodeRef: true, TargetNodeName: not null })
        {
            targets.Add(target.Value.TargetNodeName!);
        }
    }

    private static ulong ComputeLeafMasks(LoweredTree tree, int nodeIdx)
    {
        LoweredNode node = tree.Nodes[nodeIdx];
        ulong mask = node.LeafIndex >= 0 ? (1UL << node.LeafIndex) : 0UL;
        foreach (int childIdx in node.ChildIndices)
        {
            mask |= ComputeLeafMasks(tree, childIdx);
        }

        node.SubtreeLeafMask = mask;
        return mask;
    }

    // ---- Pipeline 1 fast bitmask emitter ----

    private static string EmitBitmaskFlow(
        FlowTargetInfo target,
        BehaviorTreeDefinition def,
        string rawJson,
        string flowHash,
        string blueprint,
        LoweredTree tree)
    {
        StringBuilder sb = new(8192);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        sb.AppendLine();

        string indent = BeginTypeWrapper(sb, target, blueprint, implementsReducer: true);

        // Constants
        sb.Append(indent);
        sb.Append("public const string FlowId = ");
        sb.Append(ToCSharpLiteral(def.Id));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string FlowVersion = ");
        sb.Append(ToCSharpLiteral(def.Version));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string FlowHash = ");
        sb.Append(ToCSharpLiteral(flowHash));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string Blueprint = ");
        sb.Append(ToCSharpLiteral(blueprint));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string DefinitionJson = ");
        sb.Append(ToCSharpLiteral(rawJson));
        sb.AppendLine(";");
        sb.AppendLine();

        // LeafBit enum
        sb.Append(indent);
        sb.AppendLine("[global::System.Flags]");
        sb.Append(indent);
        sb.AppendLine("public enum LeafBit : ulong");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    None = 0UL,");
        HashSet<string> usedLeafNames = new(StringComparer.Ordinal);
        for (int i = 0; i < tree.Leaves.Count; i++)
        {
            LoweredNode leaf = tree.Leaves[i];
            string label = leaf.Node.Id ?? leaf.Node switch
            {
                AgentNode a => a.AgentSlug,
                GateNode g => g.GateName,
                AwaitNode aw => aw.GateName ?? $"Await{i}",
                _ => $"Leaf{i}",
            };
            string enumName = MakeUniqueIdentifier(label, usedLeafNames, $"Leaf{i}");
            leaf.EnumName = enumName;
            sb.Append(indent);
            sb.Append("    ");
            sb.Append(enumName);
            sb.Append(" = 1UL << ");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(",");
        }

        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // GateBit enum
        sb.Append(indent);
        sb.AppendLine("[global::System.Flags]");
        sb.Append(indent);
        sb.AppendLine("public enum GateBit : ulong");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    None = 0UL,");
        HashSet<string> usedGateNames = new(StringComparer.Ordinal);
        for (int i = 0; i < tree.Gates.Count; i++)
        {
            string gateName = tree.Gates[i];
            string enumName = MakeUniqueIdentifier(gateName, usedGateNames, $"Gate{i}");
            sb.Append(indent);
            sb.Append("    ");
            sb.Append(enumName);
            sb.Append(" = 1UL << ");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(",");
        }

        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // CueId enum
        sb.Append(indent);
        sb.AppendLine("public enum CueId : ushort");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    Unknown = 0,");
        HashSet<string> usedCueNames = new(StringComparer.Ordinal) { "Unknown" };
        List<string> cueEnumNames = new(tree.Cues.Count + 1) { "Unknown" };
        for (int i = 0; i < tree.Cues.Count; i++)
        {
            string cueName = tree.Cues[i];
            string enumName = MakeUniqueIdentifier(cueName, usedCueNames, $"Cue{i + 1}");
            cueEnumNames.Add(enumName);
            sb.Append(indent);
            sb.Append("    ");
            sb.Append(enumName);
            sb.Append(" = ");
            sb.Append((i + 1).ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(",");
        }

        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // GeneratedState readonly struct
        EmitGeneratedStateStruct(sb, indent, tree);

        // Pre-allocated static effect & address arrays (0 B alloc per single-leaf transition!)
        EmitStaticEffectArrays(sb, indent, def, tree);

        // ParseCue
        sb.Append(indent);
        sb.AppendLine("public static CueId ParseCue(global::System.ReadOnlySpan<char> rawCue) => rawCue switch");
        sb.Append(indent);
        sb.AppendLine("{");
        for (int i = 0; i < tree.Cues.Count; i++)
        {
            sb.Append(indent);
            sb.Append("    ");
            sb.Append(ToCSharpLiteral(tree.Cues[i]));
            sb.Append(" => CueId.");
            sb.Append(cueEnumNames[i + 1]);
            sb.AppendLine(",");
        }

        sb.Append(indent);
        sb.AppendLine("    _ => CueId.Unknown,");
        sb.Append(indent);
        sb.AppendLine("};");
        sb.AppendLine();

        // CueToString
        sb.Append(indent);
        sb.AppendLine("private static string CueToString(CueId cue) => cue switch");
        sb.Append(indent);
        sb.AppendLine("{");
        for (int i = 0; i < tree.Cues.Count; i++)
        {
            sb.Append(indent);
            sb.Append("    CueId.");
            sb.Append(cueEnumNames[i + 1]);
            sb.Append(" => ");
            sb.Append(ToCSharpLiteral(tree.Cues[i]));
            sb.AppendLine(",");
        }

        sb.Append(indent);
        sb.AppendLine("    _ => string.Empty,");
        sb.Append(indent);
        sb.AppendLine("};");
        sb.AppendLine();

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("private static ulong BuildArtifactsMask(global::System.Collections.Generic.IReadOnlyList<string>? addedArtifacts)");
            sb.Append(indent);
            sb.AppendLine("{");
            sb.Append(indent);
            sb.AppendLine("    if (addedArtifacts is null || addedArtifacts.Count == 0)");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        return 0UL;");
            sb.Append(indent);
            sb.AppendLine("    }");
            sb.Append(indent);
            sb.AppendLine("    ulong mask = 0UL;");
            sb.Append(indent);
            sb.AppendLine("    for (int i = 0; i < addedArtifacts.Count; i++)");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        switch (addedArtifacts[i])");
            sb.Append(indent);
            sb.AppendLine("        {");
            for (int i = 0; i < tree.Artifacts.Count; i++)
            {
                sb.Append(indent);
                sb.Append("            case ");
                sb.Append(ToCSharpLiteral(tree.Artifacts[i]));
                sb.Append(": mask |= 1UL << ");
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("; break;");
            }

            sb.Append(indent);
            sb.AppendLine("        }");
            sb.Append(indent);
            sb.AppendLine("    }");
            sb.Append(indent);
            sb.AppendLine("    return mask;");
            sb.Append(indent);
            sb.AppendLine("}");
            sb.AppendLine();
        }

        // StartStruct
        sb.Append(indent);
        sb.AppendLine("public static (GeneratedState State, global::System.Collections.Generic.IReadOnlyList<global::AgentSdk.BehaviorTree.BehaviorEffect> Effects) StartStruct(decimal initialBudgetUsd = 0m)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    MutableState state = new() { RemainingBudgetUsd = initialBudgetUsd };");
        sb.Append(indent);
        sb.AppendLine("    global::AgentSdk.BehaviorTree.BehaviorEffect[]? singleFx = null;");
        sb.Append(indent);
        sb.AppendLine("    global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multiFx = null;");
        sb.Append(indent);
        sb.AppendLine("    string[]? singleAddr = null;");
        sb.Append(indent);
        sb.AppendLine("    global::System.Collections.Generic.List<string>? multiAddr = null;");
        sb.Append(indent);
        sb.AppendLine("    int steps = 0;");
        sb.Append(indent);
        sb.Append("    EnterNode_");
        sb.Append(tree.RootNodeIdx.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
        sb.Append(indent);
        sb.AppendLine("    global::System.Collections.Generic.IReadOnlyList<global::AgentSdk.BehaviorTree.BehaviorEffect> fx = multiFx is not null ? multiFx : (singleFx ?? EmptyEffects);");
        sb.Append(indent);
        sb.AppendLine("    return (state.ToGeneratedState(), fx);");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // StepStruct overloads
        sb.Append(indent);
        sb.AppendLine("public static global::AgentSdk.BehaviorTree.BehaviorStepResult<GeneratedState> StepStruct(in GeneratedState currentState, string rawCue)");
        sb.Append(indent);
        sb.AppendLine("    => StepCore(in currentState, ParseCue(rawCue), targetNodeId: null, isOwner: false, costSpentUsd: 0m, rawCue: rawCue, inputBy: null, confidence: null, addedArtifactsMask: 0UL);");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("public static global::AgentSdk.BehaviorTree.BehaviorStepResult<GeneratedState> StepStruct(in GeneratedState currentState, CueId cue)");
        sb.Append(indent);
        sb.AppendLine("    => StepCore(in currentState, cue, targetNodeId: null, isOwner: false, costSpentUsd: 0m, rawCue: CueToString(cue), inputBy: null, confidence: null, addedArtifactsMask: 0UL);");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("public static global::AgentSdk.BehaviorTree.BehaviorStepResult<GeneratedState> StepStruct(in GeneratedState currentState, global::AgentSdk.BehaviorTree.BehaviorInput input)");
        sb.Append(indent);
        sb.Append("    => StepCore(in currentState, ParseCue(input.Cue), input.TargetNodeId, input.IsOwner, input.CostSpentUsd ?? 0m, input.Cue, input.By, input.Confidence, ");
        sb.Append(tree.HasArtifacts ? "BuildArtifactsMask(input.AddedArtifacts)" : "0UL");
        sb.AppendLine(");");
        sb.AppendLine();

        // StepCore
        EmitStepCore(sb, indent, def, tree, cueEnumNames);

        // Node enter & resolve methods
        EmitNodeHelpers(sb, indent, tree, cueEnumNames);

        // Effect/Address append helpers
        EmitAppendHelpers(sb, indent);

        // Count read/write helpers
        EmitCountHelpers(sb, indent, tree);

        // Serialization helpers (zero reflection Utf8JsonWriter/Utf8JsonReader)
        EmitStateSerialization(sb, indent, tree);
        EmitInputSerialization(sb, indent);

        // Explicit IRunReducer<GeneratedState, BehaviorInput> implementation
        EmitExplicitIRunReducer(sb, indent, isEngineBacked: false);

        EndTypeWrapper(sb, target);
        return sb.ToString();
    }

    private static void EmitGeneratedStateStruct(StringBuilder sb, string indent, LoweredTree tree)
    {
        sb.Append(indent);
        sb.AppendLine("public readonly struct GeneratedState : global::System.IEquatable<GeneratedState>");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    public readonly ulong ActiveLeaves;");
        sb.Append(indent);
        sb.AppendLine("    public readonly ulong ParkedLeaves;");
        sb.Append(indent);
        sb.AppendLine("    public readonly ulong PassedGates;");
        if (tree.HasOnce)
        {
            sb.Append(indent);
            sb.AppendLine("    public readonly ulong FiredOnce;");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("    public readonly ulong PresentArtifacts;");
        }

        sb.Append(indent);
        sb.AppendLine("    public readonly decimal RemainingBudgetUsd;");
        sb.Append(indent);
        sb.AppendLine("    /// <summary>0 = Running, 1 = Parked, 2 = Completed, 3 = Escalated, 4 = Aborted.</summary>");
        sb.Append(indent);
        sb.AppendLine("    public readonly byte Status;");

        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            sb.Append(indent);
            sb.Append("    public readonly ushort Count");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(";");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            sb.Append(indent);
            sb.Append("    public readonly ushort ParPass");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(";");
            sb.Append(indent);
            sb.Append("    public readonly ushort ParFail");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(";");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    public bool IsParked => Status == 1;");
        sb.Append(indent);
        sb.AppendLine("    public bool IsTerminal => Status >= 2;");
        sb.AppendLine();

        // Constructor
        sb.Append(indent);
        sb.Append("    public GeneratedState(ulong activeLeaves, ulong parkedLeaves, ulong passedGates");
        if (tree.HasOnce)
        {
            sb.Append(", ulong firedOnce");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(", ulong presentArtifacts");
        }

        sb.Append(", decimal remainingBudgetUsd, byte status");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            sb.Append(", ushort count");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            sb.Append(", ushort parPass");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.Append(", ushort parFail");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
        }

        sb.AppendLine(")");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        ActiveLeaves = activeLeaves;");
        sb.Append(indent);
        sb.AppendLine("        ParkedLeaves = parkedLeaves;");
        sb.Append(indent);
        sb.AppendLine("        PassedGates = passedGates;");
        if (tree.HasOnce)
        {
            sb.Append(indent);
            sb.AppendLine("        FiredOnce = firedOnce;");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("        PresentArtifacts = presentArtifacts;");
        }

        sb.Append(indent);
        sb.AppendLine("        RemainingBudgetUsd = remainingBudgetUsd;");
        sb.Append(indent);
        sb.AppendLine("        Status = status;");

        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            string idxStr = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        Count");
            sb.Append(idxStr);
            sb.Append(" = count");
            sb.Append(idxStr);
            sb.AppendLine(";");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string idxStr = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        ParPass");
            sb.Append(idxStr);
            sb.Append(" = parPass");
            sb.Append(idxStr);
            sb.AppendLine(";");
            sb.Append(indent);
            sb.Append("        ParFail");
            sb.Append(idxStr);
            sb.Append(" = parFail");
            sb.Append(idxStr);
            sb.AppendLine(";");
        }

        sb.Append(indent);
        sb.AppendLine("    }");
        sb.AppendLine();

        // IEquatable<GeneratedState>
        sb.Append(indent);
        sb.AppendLine("    public bool Equals(GeneratedState other)");
        sb.Append(indent);
        sb.Append("        => ActiveLeaves == other.ActiveLeaves && ParkedLeaves == other.ParkedLeaves && PassedGates == other.PassedGates");
        if (tree.HasOnce)
        {
            sb.Append(" && FiredOnce == other.FiredOnce");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(" && PresentArtifacts == other.PresentArtifacts");
        }

        sb.Append(" && RemainingBudgetUsd == other.RemainingBudgetUsd && Status == other.Status");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(" && Count");
            sb.Append(s);
            sb.Append(" == other.Count");
            sb.Append(s);
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(" && ParPass");
            sb.Append(s);
            sb.Append(" == other.ParPass");
            sb.Append(s);
            sb.Append(" && ParFail");
            sb.Append(s);
            sb.Append(" == other.ParFail");
            sb.Append(s);
        }

        sb.AppendLine(";");
        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    public override bool Equals(object? obj) => obj is GeneratedState other && Equals(other);");
        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    public override int GetHashCode()");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        global::System.HashCode hc = new();");
        sb.Append(indent);
        sb.AppendLine("        hc.Add(ActiveLeaves);");
        sb.Append(indent);
        sb.AppendLine("        hc.Add(ParkedLeaves);");
        sb.Append(indent);
        sb.AppendLine("        hc.Add(PassedGates);");
        if (tree.HasOnce)
        {
            sb.Append(indent);
            sb.AppendLine("        hc.Add(FiredOnce);");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("        hc.Add(PresentArtifacts);");
        }

        sb.Append(indent);
        sb.AppendLine("        hc.Add(RemainingBudgetUsd);");
        sb.Append(indent);
        sb.AppendLine("        hc.Add(Status);");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            sb.Append(indent);
            sb.Append("        hc.Add(Count");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(");");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        hc.Add(ParPass");
            sb.Append(s);
            sb.AppendLine(");");
            sb.Append(indent);
            sb.Append("        hc.Add(ParFail");
            sb.Append(s);
            sb.AppendLine(");");
        }

        sb.Append(indent);
        sb.AppendLine("        return hc.ToHashCode();");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    public static bool operator ==(GeneratedState left, GeneratedState right) => left.Equals(right);");
        sb.Append(indent);
        sb.AppendLine("    public static bool operator !=(GeneratedState left, GeneratedState right) => !left.Equals(right);");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // Private mutable scratch struct passed by ref across recursion (zero 64-80B copies)
        sb.Append(indent);
        sb.AppendLine("private struct MutableState");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    public ulong ActiveLeaves;");
        sb.Append(indent);
        sb.AppendLine("    public ulong ParkedLeaves;");
        sb.Append(indent);
        sb.AppendLine("    public ulong PassedGates;");
        if (tree.HasOnce)
        {
            sb.Append(indent);
            sb.AppendLine("    public ulong FiredOnce;");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("    public ulong PresentArtifacts;");
        }

        sb.Append(indent);
        sb.AppendLine("    public decimal RemainingBudgetUsd;");
        sb.Append(indent);
        sb.AppendLine("    public byte Status;");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            sb.Append(indent);
            sb.Append("    public ushort Count");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(";");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("    public ushort ParPass");
            sb.Append(s);
            sb.AppendLine(";");
            sb.Append(indent);
            sb.Append("    public ushort ParFail");
            sb.Append(s);
            sb.AppendLine(";");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    public readonly bool IsParked => Status == 1;");
        sb.Append(indent);
        sb.AppendLine("    public readonly bool IsTerminal => Status >= 2;");
        sb.AppendLine();
        sb.Append(indent);
        sb.Append("    public readonly GeneratedState ToGeneratedState() => new(ActiveLeaves, ParkedLeaves, PassedGates");
        if (tree.HasOnce)
        {
            sb.Append(", FiredOnce");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(", PresentArtifacts");
        }

        sb.Append(", RemainingBudgetUsd, Status");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            sb.Append(", Count");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(", ParPass");
            sb.Append(s);
            sb.Append(", ParFail");
            sb.Append(s);
        }

        sb.AppendLine(");");
        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    public static MutableState From(in GeneratedState s) => new()");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        ActiveLeaves = s.ActiveLeaves,");
        sb.Append(indent);
        sb.AppendLine("        ParkedLeaves = s.ParkedLeaves,");
        sb.Append(indent);
        sb.AppendLine("        PassedGates = s.PassedGates,");
        if (tree.HasOnce)
        {
            sb.Append(indent);
            sb.AppendLine("        FiredOnce = s.FiredOnce,");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("        PresentArtifacts = s.PresentArtifacts,");
        }

        sb.Append(indent);
        sb.AppendLine("        RemainingBudgetUsd = s.RemainingBudgetUsd,");
        sb.Append(indent);
        sb.AppendLine("        Status = s.Status,");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        Count");
            sb.Append(s);
            sb.Append(" = s.Count");
            sb.Append(s);
            sb.AppendLine(",");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        ParPass");
            sb.Append(s);
            sb.Append(" = s.ParPass");
            sb.Append(s);
            sb.AppendLine(",");
            sb.Append(indent);
            sb.Append("        ParFail");
            sb.Append(s);
            sb.Append(" = s.ParFail");
            sb.Append(s);
            sb.AppendLine(",");
        }

        sb.Append(indent);
        sb.AppendLine("    };");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static bool IsDirectLeafParallel(LoweredTree tree, LoweredNode parNode)
    {
        if (parNode.Node is not ParallelNode || parNode.ChildIndices.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < parNode.ChildIndices.Count; i++)
        {
            LoweredNode child = tree.Nodes[parNode.ChildIndices[i]];
            if (child.LeafIndex < 0 ||
                child.Node is not (AgentNode or GateNode or AwaitNode) ||
                child.NodeScopedCountSlots.Count > 0 ||
                child.NodeScopedOnceBits.Count > 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void AppendLeafEnterEffect(StringBuilder sb, LoweredNode leaf)
    {
        string leafId = leaf.Node.Id ?? leaf.Address;
        switch (leaf.Node)
        {
            case AgentNode agent:
                sb.Append("new global::AgentSdk.BehaviorTree.SpawnAgentEffect(");
                sb.Append(ToCSharpLiteral(agent.AgentSlug));
                sb.Append(", ");
                sb.Append(ToCSharpLiteral(leafId));
                sb.Append(", ");
                sb.Append(agent.PromptTemplate is null ? "null" : ToCSharpLiteral(agent.PromptTemplate));
                sb.Append(", ");
                sb.Append(ToCSharpLiteral(agent.SessionMode));
                if (agent.Placement is not null)
                {
                    sb.Append(", ");
                    AppendPlacementInitializer(sb, agent.Placement);
                }

                sb.Append(')');
                break;
            case GateNode gate:
                sb.Append("new global::AgentSdk.BehaviorTree.EvaluateGateEffect(");
                sb.Append(ToCSharpLiteral(gate.GateName));
                sb.Append(", ");
                sb.Append(ToCSharpLiteral(leafId));
                if (gate.Placement is not null)
                {
                    sb.Append(", ");
                    AppendPlacementInitializer(sb, gate.Placement);
                }

                sb.Append(')');
                break;
            case AwaitNode awaitNode:
                if (!string.IsNullOrWhiteSpace(awaitNode.GateName))
                {
                    sb.Append("new global::AgentSdk.BehaviorTree.EvaluateGateEffect(");
                    sb.Append(ToCSharpLiteral(awaitNode.GateName!));
                    sb.Append(", ");
                    sb.Append(ToCSharpLiteral(leafId));
                    sb.Append(')');
                }
                else
                {
                    sb.Append("new global::AgentSdk.BehaviorTree.ParkForHumanEffect(");
                    sb.Append(ToCSharpLiteral(awaitNode.Reason ?? "Awaiting human decision."));
                    sb.Append(", ");
                    sb.Append(ToCSharpLiteral(leafId));
                    sb.Append(')');
                }

                break;
        }
    }

    private static void AppendPlacementInitializer(StringBuilder sb, NodePlacementSpec placement)
    {
        sb.Append("new global::AgentSdk.BehaviorTree.NodePlacementSpec { ");
        bool wrote = false;
        if (placement.TargetWorkerId is not null)
        {
            sb.Append("TargetWorkerId = new global::AgentSdk.Abstractions.Identifiers.WorkerId(");
            sb.Append(ToCSharpLiteral(placement.TargetWorkerId));
            sb.Append(')');
            wrote = true;
        }

        if (placement.StrictTarget)
        {
            if (wrote)
            {
                sb.Append(", ");
            }

            sb.Append("StrictTarget = true");
            wrote = true;
        }

        if (placement.PlacementTags.Count > 0)
        {
            if (wrote)
            {
                sb.Append(", ");
            }

            sb.Append("PlacementTags = ");
            AppendStringArrayLiteral(sb, placement.PlacementTags);
            wrote = true;
        }

        if (placement.RequiredHostCapabilities.Count > 0)
        {
            if (wrote)
            {
                sb.Append(", ");
            }

            sb.Append("RequiredHostCapabilities = ");
            AppendStringArrayLiteral(sb, placement.RequiredHostCapabilities);
        }

        sb.Append(" }");
    }

    private static void AppendStringArrayLiteral(StringBuilder sb, IReadOnlyList<string> values)
    {
        sb.Append('[');
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(ToCSharpLiteral(values[i]));
        }

        sb.Append(']');
    }

    private static void EmitStaticEffectArrays(StringBuilder sb, string indent, BehaviorTreeDefinition def, LoweredTree tree)
    {
        sb.Append(indent);
        sb.AppendLine("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] EmptyEffects = [];");
        sb.Append(indent);
        sb.AppendLine("private static readonly string[] EmptyAddresses = [];");
        sb.Append(indent);
        sb.Append("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] CompleteEffects = [new global::AgentSdk.BehaviorTree.CompleteRunEffect(\"done\", ");
        sb.Append(ToCSharpLiteral(def.Id));
        sb.AppendLine(")];");
        sb.Append(indent);
        sb.Append("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] AbortEffects = [new global::AgentSdk.BehaviorTree.CompleteRunEffect(\"aborted\", ");
        sb.Append(ToCSharpLiteral(def.Id));
        sb.AppendLine(")];");
        sb.Append(indent);
        sb.Append("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] EscalateEffects = [new global::AgentSdk.BehaviorTree.EscalateEffect(\"Escalated.\", ");
        sb.Append(ToCSharpLiteral(def.Id));
        sb.AppendLine(")];");
        sb.Append(indent);
        sb.AppendLine("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] ParkEffects = [new global::AgentSdk.BehaviorTree.ParkForHumanEffect(\"Parked by reflex.\", \"active\")];");

        for (int i = 0; i < tree.Leaves.Count; i++)
        {
            LoweredNode leaf = tree.Leaves[i];
            string leafId = leaf.Node.Id ?? leaf.Address;
            string iStr = i.ToString(CultureInfo.InvariantCulture);

            sb.Append(indent);
            sb.Append("private static readonly string[] LeafAddr_");
            sb.Append(iStr);
            sb.Append(" = [");
            sb.Append(ToCSharpLiteral(leaf.Address));
            sb.AppendLine("];");

            sb.Append(indent);
            sb.Append("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] LeafEnterFx_");
            sb.Append(iStr);
            sb.Append(" = [");
            AppendLeafEnterEffect(sb, leaf);
            sb.AppendLine("];");

            if (leaf.Node is AgentNode)
            {
                sb.Append(indent);
                sb.Append("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] LeafCancelFx_");
                sb.Append(iStr);
                sb.Append(" = [new global::AgentSdk.BehaviorTree.CancelAgentEffect(");
                sb.Append(ToCSharpLiteral(leafId));
                sb.AppendLine(", \"Cancelled by parallel short-circuit.\")];");
            }
        }

        // Pre-allocated parallel enter arrays when all branches are direct leaves
        for (int i = 0; i < tree.Nodes.Count; i++)
        {
            LoweredNode node = tree.Nodes[i];
            if (!IsDirectLeafParallel(tree, node))
            {
                continue;
            }

            sb.Append(indent);
            sb.Append("private static readonly global::AgentSdk.BehaviorTree.BehaviorEffect[] ParallelEnterFx_");
            sb.Append(node.ParallelSlot.ToString(CultureInfo.InvariantCulture));
            sb.Append(" = [");
            for (int c = 0; c < node.ChildIndices.Count; c++)
            {
                if (c > 0)
                {
                    sb.Append(", ");
                }

                AppendLeafEnterEffect(sb, tree.Nodes[node.ChildIndices[c]]);
            }

            sb.AppendLine("];");
        }

        sb.AppendLine();
    }

    private static void EmitStepCore(
        StringBuilder sb,
        string indent,
        BehaviorTreeDefinition def,
        LoweredTree tree,
        List<string> cueEnumNames)
    {
        sb.Append(indent);
        sb.AppendLine("private static global::AgentSdk.BehaviorTree.BehaviorStepResult<GeneratedState> StepCore(in GeneratedState currentState, CueId cue, string? targetNodeId, bool isOwner, decimal costSpentUsd, string rawCue = \"\", string? inputBy = null, double? confidence = null, ulong addedArtifactsMask = 0UL)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    if (currentState.IsTerminal)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        return new(currentState, EmptyEffects, EmptyAddresses, 1, WasRejected: true, RejectionReason: \"Run has already terminated.\");");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    MutableState state = MutableState.From(in currentState);");
        sb.Append(indent);
        sb.AppendLine("    if (costSpentUsd > 0m) { state.RemainingBudgetUsd -= costSpentUsd; }");
        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("    if (addedArtifactsMask != 0UL) { state.PresentArtifacts |= addedArtifactsMask; }");
        }

        sb.Append(indent);
        sb.AppendLine("    global::AgentSdk.BehaviorTree.BehaviorEffect[]? singleFx = null;");
        sb.Append(indent);
        sb.AppendLine("    global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multiFx = null;");
        sb.Append(indent);
        sb.AppendLine("    string[]? singleAddr = null;");
        sb.Append(indent);
        sb.AppendLine("    global::System.Collections.Generic.List<string>? multiAddr = null;");
        sb.Append(indent);
        sb.AppendLine("    int steps = 1;");
        sb.AppendLine();

        // Root reflexes
        bool hasParkReflex = false;
        bool hasResumeReflex = false;
        bool hasAbortReflex = false;
        bool hasEscalateReflex = false;

        foreach (LoweredRule reflex in tree.RootReflexes)
        {
            foreach (int cid in reflex.CueIds)
            {
                string cueText = tree.Cues[cid - 1];
                if (string.Equals(cueText, "PARK", StringComparison.Ordinal))
                {
                    hasParkReflex = true;
                }
                else if (string.Equals(cueText, "RESUME", StringComparison.Ordinal))
                {
                    hasResumeReflex = true;
                }
                else if (string.Equals(cueText, "ABORT", StringComparison.Ordinal))
                {
                    hasAbortReflex = true;
                }
                else if (string.Equals(cueText, "ESCALATE", StringComparison.Ordinal))
                {
                    hasEscalateReflex = true;
                }
            }

            EmitRuleCheck(sb, indent + "    ", tree, reflex, cueEnumNames, isRootReflex: true, owningNodeIdx: -1);
        }

        // Built-in fallback reflexes
        if (!hasParkReflex)
        {
            int parkId = tree.GetCueId("PARK");
            sb.Append(indent);
            sb.Append("    if (cue == CueId.");
            sb.Append(cueEnumNames[parkId]);
            sb.AppendLine(" && !state.IsParked)");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        state.ParkedLeaves = state.ActiveLeaves;");
            sb.Append(indent);
            sb.AppendLine("        state.ActiveLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("        state.Status = 1;");
            sb.Append(indent);
            sb.AppendLine("        return new(state.ToGeneratedState(), ParkEffects, EmptyAddresses, steps);");
            sb.Append(indent);
            sb.AppendLine("    }");
        }

        if (!hasResumeReflex)
        {
            int resumeId = tree.GetCueId("RESUME");
            sb.Append(indent);
            sb.Append("    if (cue == CueId.");
            sb.Append(cueEnumNames[resumeId]);
            sb.AppendLine(" && state.IsParked)");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        state.ActiveLeaves = state.ParkedLeaves;");
            sb.Append(indent);
            sb.AppendLine("        state.ParkedLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("        state.Status = 0;");
            sb.Append(indent);
            sb.AppendLine("        return new(state.ToGeneratedState(), EmptyEffects, EmptyAddresses, steps);");
            sb.Append(indent);
            sb.AppendLine("    }");
        }

        if (!hasAbortReflex)
        {
            int abortId = tree.GetCueId("ABORT");
            sb.Append(indent);
            sb.Append("    if (cue == CueId.");
            sb.Append(cueEnumNames[abortId]);
            sb.AppendLine(")");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        state.ActiveLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("        state.ParkedLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("        state.Status = 4;");
            sb.Append(indent);
            sb.AppendLine("        return new(state.ToGeneratedState(), AbortEffects, EmptyAddresses, steps);");
            sb.Append(indent);
            sb.AppendLine("    }");
        }

        if (!hasEscalateReflex)
        {
            int escId = tree.GetCueId("ESCALATE");
            sb.Append(indent);
            sb.Append("    if (cue == CueId.");
            sb.Append(cueEnumNames[escId]);
            sb.AppendLine(")");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        state.ActiveLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("        state.ParkedLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("        state.Status = 3;");
            sb.Append(indent);
            sb.AppendLine("        return new(state.ToGeneratedState(), EscalateEffects, EmptyAddresses, steps);");
            sb.Append(indent);
            sb.AppendLine("    }");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    if (state.IsParked)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        return new(currentState, EmptyEffects, EmptyAddresses, 1, WasRejected: true, RejectionReason: \"Run is parked.\");");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.AppendLine();

        // Dispatch active leaves via BitOperations.TrailingZeroCount (O(active leaves))
        if (tree.Leaves.Count > 0)
        {
            sb.Append(indent);
            sb.AppendLine("    ulong pendingLeaves = state.ActiveLeaves;");
            sb.Append(indent);
            sb.AppendLine("    while (pendingLeaves != 0UL)");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        int leafIdx = global::System.Numerics.BitOperations.TrailingZeroCount(pendingLeaves);");
            sb.Append(indent);
            sb.AppendLine("        pendingLeaves &= pendingLeaves - 1UL;");
            sb.Append(indent);
            sb.AppendLine("        switch (leafIdx)");
            sb.Append(indent);
            sb.AppendLine("        {");

            string caseIndent = indent + "            ";
            for (int i = 0; i < tree.Leaves.Count; i++)
            {
                LoweredNode leaf = tree.Leaves[i];
                string leafId = leaf.Node.Id ?? leaf.Address;
                string iStr = i.ToString(CultureInfo.InvariantCulture);
                string bitExpr = $"(1UL << {iStr})";

                sb.Append(caseIndent);
                sb.Append("case ");
                sb.Append(iStr);
                sb.AppendLine(":");
                sb.Append(caseIndent);
                sb.Append("    if (targetNodeId is null || string.Equals(targetNodeId, ");
                sb.Append(ToCSharpLiteral(leafId));
                sb.AppendLine(", global::System.StringComparison.Ordinal))");
                sb.Append(caseIndent);
                sb.AppendLine("    {");

                switch (leaf.Node)
                {
                    case AgentNode agent:
                        int doneCueId = tree.GetCueId(agent.DoneCue);
                        sb.Append(caseIndent);
                        sb.Append("        if (cue == CueId.");
                        sb.Append(cueEnumNames[doneCueId]);
                        sb.AppendLine(")");
                        sb.Append(caseIndent);
                        sb.AppendLine("        {");
                        if (agent.MutatesWorkspace)
                        {
                            sb.Append(caseIndent);
                            sb.AppendLine("            state.PassedGates = 0UL;");
                        }

                        if (agent.ProducesArtifacts is { Count: > 0 } produced)
                        {
                            ulong producedArtifactsMask = 0UL;
                            foreach (string art in produced)
                            {
                                int ai = tree.GetArtifactIndex(art);
                                if (ai >= 0)
                                {
                                    producedArtifactsMask |= 1UL << ai;
                                }
                            }

                            if (producedArtifactsMask != 0UL)
                            {
                                sb.Append(caseIndent);
                                sb.Append("            state.PresentArtifacts |= 0x");
                                sb.Append(producedArtifactsMask.ToString("X", CultureInfo.InvariantCulture));
                                sb.AppendLine("UL;");
                            }
                        }

                        sb.Append(caseIndent);
                        sb.Append("            state.ActiveLeaves &= ~");
                        sb.Append(bitExpr);
                        sb.AppendLine(";");
                        sb.Append(caseIndent);
                        sb.Append("            AddAddr(LeafAddr_");
                        sb.Append(iStr);
                        sb.AppendLine(", ref singleAddr, ref multiAddr);");
                        sb.Append(caseIndent);
                        sb.Append("            ResolveNode_");
                        sb.Append(leaf.Index.ToString(CultureInfo.InvariantCulture));
                        sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        sb.Append(caseIndent);
                        sb.AppendLine("            GeneratedState finalState = state.ToGeneratedState();");
                        sb.Append(caseIndent);
                        sb.AppendLine("            return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
                        sb.Append(caseIndent);
                        sb.AppendLine("        }");

                        if (!string.IsNullOrWhiteSpace(agent.FailCue))
                        {
                            int failCueId = tree.GetCueId(agent.FailCue!);
                            sb.Append(caseIndent);
                            sb.Append("        if (cue == CueId.");
                            sb.Append(cueEnumNames[failCueId]);
                            sb.AppendLine(")");
                            sb.Append(caseIndent);
                            sb.AppendLine("        {");
                            if (agent.MutatesWorkspace)
                            {
                                sb.Append(caseIndent);
                                sb.AppendLine("            state.PassedGates = 0UL;");
                            }

                            sb.Append(caseIndent);
                            sb.Append("            state.ActiveLeaves &= ~");
                            sb.Append(bitExpr);
                            sb.AppendLine(";");
                            sb.Append(caseIndent);
                            sb.Append("            AddAddr(LeafAddr_");
                            sb.Append(iStr);
                            sb.AppendLine(", ref singleAddr, ref multiAddr);");
                            EmitSpendCheck(sb, caseIndent + "            ", tree, leaf, agent.SpendOnFail);
                            EmitNextOrResolveFail(sb, caseIndent + "            ", tree, leaf, agent.OnFail);
                            sb.Append(caseIndent);
                            sb.AppendLine("            GeneratedState finalState = state.ToGeneratedState();");
                            sb.Append(caseIndent);
                            sb.AppendLine("            return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
                            sb.Append(caseIndent);
                            sb.AppendLine("        }");
                        }

                        break;

                    case GateNode gate:
                        int passCueId = tree.GetCueId(gate.PassCue);
                        int failGateCueId = tree.GetCueId(gate.FailCue);
                        int gateIdx = tree.GetGateIndex(gate.GateName);
                        sb.Append(caseIndent);
                        sb.Append("        if (cue == CueId.");
                        sb.Append(cueEnumNames[passCueId]);
                        sb.AppendLine(")");
                        sb.Append(caseIndent);
                        sb.AppendLine("        {");
                        if (gate.MarkGateOnPass)
                        {
                            sb.Append(caseIndent);
                            sb.Append("            state.PassedGates |= 1UL << ");
                            sb.Append(gateIdx.ToString(CultureInfo.InvariantCulture));
                            sb.AppendLine(";");
                        }

                        sb.Append(caseIndent);
                        sb.Append("            state.ActiveLeaves &= ~");
                        sb.Append(bitExpr);
                        sb.AppendLine(";");
                        sb.Append(caseIndent);
                        sb.Append("            AddAddr(LeafAddr_");
                        sb.Append(iStr);
                        sb.AppendLine(", ref singleAddr, ref multiAddr);");
                        sb.Append(caseIndent);
                        sb.Append("            ResolveNode_");
                        sb.Append(leaf.Index.ToString(CultureInfo.InvariantCulture));
                        sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        sb.Append(caseIndent);
                        sb.AppendLine("            GeneratedState finalState = state.ToGeneratedState();");
                        sb.Append(caseIndent);
                        sb.AppendLine("            return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
                        sb.Append(caseIndent);
                        sb.AppendLine("        }");

                        sb.Append(caseIndent);
                        sb.Append("        if (cue == CueId.");
                        sb.Append(cueEnumNames[failGateCueId]);
                        sb.AppendLine(")");
                        sb.Append(caseIndent);
                        sb.AppendLine("        {");
                        if (gate.ClearGatesOnFail)
                        {
                            sb.Append(caseIndent);
                            sb.AppendLine("            state.PassedGates = 0UL;");
                        }

                        sb.Append(caseIndent);
                        sb.Append("            state.ActiveLeaves &= ~");
                        sb.Append(bitExpr);
                        sb.AppendLine(";");
                        sb.Append(caseIndent);
                        sb.Append("            AddAddr(LeafAddr_");
                        sb.Append(iStr);
                        sb.AppendLine(", ref singleAddr, ref multiAddr);");
                        EmitSpendCheck(sb, caseIndent + "            ", tree, leaf, gate.SpendOnFail);
                        EmitNextOrResolveFail(sb, caseIndent + "            ", tree, leaf, gate.OnFail);
                        sb.Append(caseIndent);
                        sb.AppendLine("            GeneratedState finalState = state.ToGeneratedState();");
                        sb.Append(caseIndent);
                        sb.AppendLine("            return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
                        sb.Append(caseIndent);
                        sb.AppendLine("        }");
                        break;

                    case AwaitNode awaitNode:
                        foreach (LoweredRule branch in leaf.AwaitRules)
                        {
                            EmitRuleCheck(sb, caseIndent + "        ", tree, branch, cueEnumNames, isRootReflex: false, owningNodeIdx: leaf.Index);
                        }

                        if (awaitNode.Otherwise.HasValue)
                        {
                            sb.Append(caseIndent);
                            sb.Append("        state.ActiveLeaves &= ~");
                            sb.Append(bitExpr);
                            sb.AppendLine(";");
                            EmitNextTarget(sb, caseIndent + "        ", tree, leaf, awaitNode.Otherwise.Value);
                            sb.Append(caseIndent);
                            sb.AppendLine("        GeneratedState finalState = state.ToGeneratedState();");
                            sb.Append(caseIndent);
                            sb.AppendLine("        return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
                        }

                        break;
                }

                sb.Append(caseIndent);
                sb.AppendLine("    }");
                sb.Append(caseIndent);
                sb.AppendLine("    break;");
            }

            sb.Append(indent);
            sb.AppendLine("        }");
            sb.Append(indent);
            sb.AppendLine("    }");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("    return new(currentState, EmptyEffects, EmptyAddresses, 1, WasRejected: true, RejectionReason: \"No active leaf or reflex matched the cue.\");");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitRuleCheck(
        StringBuilder sb,
        string indent,
        LoweredTree tree,
        LoweredRule lr,
        List<string> cueEnumNames,
        bool isRootReflex,
        int owningNodeIdx)
    {
        RuleNode rule = lr.Rule;
        sb.Append(indent);
        sb.Append("if (");
        sb.Append('(');
        for (int i = 0; i < lr.CueIds.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(" || ");
            }

            sb.Append("cue == CueId.");
            sb.Append(cueEnumNames[lr.CueIds[i]]);
        }

        sb.Append(')');

        if (rule.ByOwner)
        {
            sb.Append(" && isOwner");
        }

        if (lr.OnceBit >= 0)
        {
            sb.Append(" && (state.FiredOnce & (1UL << ");
            sb.Append(lr.OnceBit.ToString(CultureInfo.InvariantCulture));
            sb.Append(")) == 0UL");
        }

        if (rule.RequiresGates is { Count: > 0 } reqGates)
        {
            ulong mask = 0UL;
            foreach (string g in reqGates)
            {
                int gi = tree.GetGateIndex(g);
                if (gi >= 0)
                {
                    mask |= 1UL << gi;
                }
            }

            if (mask != 0UL)
            {
                sb.Append(" && (state.PassedGates & 0x");
                sb.Append(mask.ToString("X", CultureInfo.InvariantCulture));
                sb.Append("UL) == 0x");
                sb.Append(mask.ToString("X", CultureInfo.InvariantCulture));
                sb.Append("UL");
            }
        }

        if (!string.IsNullOrWhiteSpace(rule.RequiredArtifact))
        {
            int artIdx = tree.GetArtifactIndex(rule.RequiredArtifact!);
            if (artIdx >= 0)
            {
                sb.Append(" && (state.PresentArtifacts & (1UL << ");
                sb.Append(artIdx.ToString(CultureInfo.InvariantCulture));
                sb.Append(")) != 0UL");
            }
            else
            {
                sb.Append(" && false");
            }
        }

        if (rule.BudgetCostUsd.HasValue && rule.BudgetCostUsd.Value > 0m)
        {
            sb.Append(" && state.RemainingBudgetUsd >= ");
            sb.Append(rule.BudgetCostUsd.Value.ToString(CultureInfo.InvariantCulture));
            sb.Append('m');
        }

        LoweredNode? owner = owningNodeIdx >= 0 ? tree.Nodes[owningNodeIdx] : null;
        if (!string.IsNullOrWhiteSpace(rule.Guard))
        {
            if (lr.LoweredGuard is not null)
            {
                sb.Append(" && (");
                sb.Append(lr.LoweredGuard);
                sb.Append(')');
            }
            else
            {
                sb.Append(" && false");
            }
        }

        sb.AppendLine(")");
        sb.Append(indent);
        sb.AppendLine("{");

        if (owner is not null && owner.LeafIndex >= 0)
        {
            sb.Append(indent);
            sb.Append("    state.ActiveLeaves &= ~(1UL << ");
            sb.Append(owner.LeafIndex.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(");");
        }

        if (rule.ClearPassedGates)
        {
            sb.Append(indent);
            sb.AppendLine("    state.PassedGates = 0UL;");
        }

        if (!string.IsNullOrWhiteSpace(rule.MarkGatePassed))
        {
            int gi = tree.GetGateIndex(rule.MarkGatePassed!);
            sb.Append(indent);
            sb.Append("    state.PassedGates |= 1UL << ");
            sb.Append(gi.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(";");
        }

        if (lr.OnceBit >= 0)
        {
            sb.Append(indent);
            sb.Append("    state.FiredOnce |= 1UL << ");
            sb.Append(lr.OnceBit.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(";");
        }

        if (rule.BudgetCostUsd.HasValue && rule.BudgetCostUsd.Value > 0m)
        {
            sb.Append(indent);
            sb.Append("    state.RemainingBudgetUsd -= ");
            sb.Append(rule.BudgetCostUsd.Value.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("m;");
        }

        if (owner is not null && rule.Spends is { Count: > 0 } spends)
        {
            foreach (string sName in spends)
            {
                EmitSpendCheck(sb, indent + "    ", tree, owner, sName);
            }
        }

        if (isRootReflex)
        {
            if (rule.Then.Directive == FlowDirective.Park)
            {
                sb.Append(indent);
                sb.AppendLine("    if (!state.IsParked)");
                sb.Append(indent);
                sb.AppendLine("    {");
                sb.Append(indent);
                sb.AppendLine("        state.ParkedLeaves = state.ActiveLeaves;");
                sb.Append(indent);
                sb.AppendLine("        state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("        state.Status = 1;");
                sb.Append(indent);
                sb.AppendLine("        return new(state.ToGeneratedState(), ParkEffects, EmptyAddresses, steps);");
                sb.Append(indent);
                sb.AppendLine("    }");
                sb.Append(indent);
                sb.AppendLine("    return new(currentState, EmptyEffects, EmptyAddresses, 1, WasRejected: true, RejectionReason: \"Already parked.\");");
            }
            else if (rule.Then.Directive == FlowDirective.Resume)
            {
                sb.Append(indent);
                sb.AppendLine("    if (state.IsParked)");
                sb.Append(indent);
                sb.AppendLine("    {");
                sb.Append(indent);
                sb.AppendLine("        state.ActiveLeaves = state.ParkedLeaves;");
                sb.Append(indent);
                sb.AppendLine("        state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("        state.Status = 0;");
                sb.Append(indent);
                sb.AppendLine("        return new(state.ToGeneratedState(), EmptyEffects, EmptyAddresses, steps);");
                sb.Append(indent);
                sb.AppendLine("    }");
                sb.Append(indent);
                sb.AppendLine("    return new(currentState, EmptyEffects, EmptyAddresses, 1, WasRejected: true, RejectionReason: \"Run is not parked.\");");
            }
            else
            {
                EmitNextTarget(sb, indent + "    ", tree, owner: null, rule.Then);
                sb.Append(indent);
                sb.AppendLine("    GeneratedState finalState = state.ToGeneratedState();");
                sb.Append(indent);
                sb.AppendLine("    return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
            }
        }
        else
        {
            EmitNextTarget(sb, indent + "    ", tree, owner, rule.Then);
            sb.Append(indent);
            sb.AppendLine("    GeneratedState finalState = state.ToGeneratedState();");
            sb.Append(indent);
            sb.AppendLine("    return BuildResult(in finalState, singleFx, multiFx, singleAddr, multiAddr, steps);");
        }

        sb.Append(indent);
        sb.AppendLine("}");
    }

    private static void EmitSpendCheck(StringBuilder sb, string indent, LoweredTree tree, LoweredNode owner, string? spendName)
    {
        if (string.IsNullOrWhiteSpace(spendName) || !owner.VisibleCounts.TryGetValue(spendName!, out int slotIdx))
        {
            return;
        }

        LoweredCountSlot slot = tree.CountSlots[slotIdx];
        string slotStr = slotIdx.ToString(CultureInfo.InvariantCulture);
        sb.Append(indent);
        sb.Append("if (state.Count");
        sb.Append(slotStr);
        sb.Append(" >= ");
        sb.Append(slot.Cap.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine(")");
        sb.Append(indent);
        sb.AppendLine("{");
        EmitNextTarget(sb, indent + "    ", tree, owner, slot.Exhausted);
        sb.Append(indent);
        sb.AppendLine("    GeneratedState exhaustedState = state.ToGeneratedState();");
        sb.Append(indent);
        sb.AppendLine("    return BuildResult(in exhaustedState, singleFx, multiFx, singleAddr, multiAddr, steps);");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.Append(indent);
        sb.Append("state.Count");
        sb.Append(slotStr);
        sb.AppendLine("++;");
    }

    private static void EmitNextOrResolveFail(StringBuilder sb, string indent, LoweredTree tree, LoweredNode node, NextTarget? target)
    {
        if (target.HasValue)
        {
            EmitNextTarget(sb, indent, tree, node, target.Value);
        }
        else
        {
            sb.Append(indent);
            sb.Append("ResolveNode_");
            sb.Append(node.Index.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("(ref state, succeeded: false, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
        }
    }

    private static void EmitNextTarget(StringBuilder sb, string indent, LoweredTree tree, LoweredNode? owner, NextTarget target)
    {
        if (target.IsNodeRef && target.TargetNodeName is not null && tree.JumpTargetNodes.TryGetValue(target.TargetNodeName, out int jtIdx))
        {
            sb.Append(indent);
            sb.AppendLine("state.ActiveLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("state.ParkedLeaves = 0UL;");
            sb.Append(indent);
            sb.AppendLine("state.Status = 0;");
            sb.Append(indent);
            sb.Append("EnterNode_");
            sb.Append(jtIdx.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
            return;
        }

        switch (target.Directive)
        {
            case FlowDirective.Succeed:
                if (owner is not null)
                {
                    sb.Append(indent);
                    sb.Append("ResolveNode_");
                    sb.Append(owner.Index.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                }
                else
                {
                    sb.Append(indent);
                    sb.AppendLine("state.ActiveLeaves = 0UL;");
                    sb.Append(indent);
                    sb.AppendLine("state.ParkedLeaves = 0UL;");
                    sb.Append(indent);
                    sb.AppendLine("state.Status = 2;");
                    sb.Append(indent);
                    sb.AppendLine("AddFx(CompleteEffects, ref singleFx, ref multiFx);");
                }

                break;

            case FlowDirective.Fail:
                if (owner is not null)
                {
                    sb.Append(indent);
                    sb.Append("ResolveNode_");
                    sb.Append(owner.Index.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("(ref state, succeeded: false, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                }
                else
                {
                    sb.Append(indent);
                    sb.AppendLine("state.ActiveLeaves = 0UL;");
                    sb.Append(indent);
                    sb.AppendLine("state.ParkedLeaves = 0UL;");
                    sb.Append(indent);
                    sb.AppendLine("state.Status = 3;");
                    sb.Append(indent);
                    sb.AppendLine("AddFx(EscalateEffects, ref singleFx, ref multiFx);");
                }

                break;

            case FlowDirective.Retry:
                int retryIdx = owner is not null ? owner.Index : tree.RootNodeIdx;
                sb.Append(indent);
                sb.Append("ReenterNode_");
                sb.Append(retryIdx.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                break;

            case FlowDirective.Park:
                sb.Append(indent);
                sb.AppendLine("state.ParkedLeaves = state.ActiveLeaves;");
                sb.Append(indent);
                sb.AppendLine("state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.Status = 1;");
                sb.Append(indent);
                sb.AppendLine("AddFx(ParkEffects, ref singleFx, ref multiFx);");
                break;

            case FlowDirective.Resume:
                sb.Append(indent);
                sb.AppendLine("state.ActiveLeaves = state.ParkedLeaves;");
                sb.Append(indent);
                sb.AppendLine("state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.Status = 0;");
                break;

            case FlowDirective.Complete:
                sb.Append(indent);
                sb.AppendLine("state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.Status = 2;");
                sb.Append(indent);
                sb.AppendLine("AddFx(CompleteEffects, ref singleFx, ref multiFx);");
                break;

            case FlowDirective.Abort:
                sb.Append(indent);
                sb.AppendLine("state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.Status = 4;");
                sb.Append(indent);
                sb.AppendLine("AddFx(AbortEffects, ref singleFx, ref multiFx);");
                break;

            case FlowDirective.Escalate:
            default:
                sb.Append(indent);
                sb.AppendLine("state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("state.Status = 3;");
                sb.Append(indent);
                sb.AppendLine("AddFx(EscalateEffects, ref singleFx, ref multiFx);");
                break;
        }
    }

    private static void EmitNodeHelpers(StringBuilder sb, string indent, LoweredTree tree, List<string> _)
    {
        for (int i = 0; i < tree.Nodes.Count; i++)
        {
            LoweredNode n = tree.Nodes[i];
            string iStr = i.ToString(CultureInfo.InvariantCulture);

            // EnterNode_i (resets node-scoped counts & once latches)
            sb.Append(indent);
            sb.Append("private static void EnterNode_");
            sb.Append(iStr);
            sb.AppendLine("(ref MutableState state, ref global::AgentSdk.BehaviorTree.BehaviorEffect[]? singleFx, ref global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multiFx, ref string[]? singleAddr, ref global::System.Collections.Generic.List<string>? multiAddr, ref int steps)");
            sb.Append(indent);
            sb.AppendLine("{");
            foreach (int slotIdx in n.NodeScopedCountSlots)
            {
                sb.Append(indent);
                sb.Append("    state.Count");
                sb.Append(slotIdx.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine(" = 0;");
            }

            if (n.NodeScopedOnceBits.Count > 0)
            {
                ulong clearMask = 0UL;
                foreach (int bit in n.NodeScopedOnceBits)
                {
                    clearMask |= 1UL << bit;
                }

                sb.Append(indent);
                sb.Append("    state.FiredOnce &= ~0x");
                sb.Append(clearMask.ToString("X", CultureInfo.InvariantCulture));
                sb.AppendLine("UL;");
            }

            sb.Append(indent);
            sb.Append("    ReenterNode_");
            sb.Append(iStr);
            sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
            sb.Append(indent);
            sb.AppendLine("}");
            sb.AppendLine();

            // ReenterNode_i (preserves node-scoped counts for Retry)
            sb.Append(indent);
            sb.Append("private static void ReenterNode_");
            sb.Append(iStr);
            sb.AppendLine("(ref MutableState state, ref global::AgentSdk.BehaviorTree.BehaviorEffect[]? singleFx, ref global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multiFx, ref string[]? singleAddr, ref global::System.Collections.Generic.List<string>? multiAddr, ref int steps)");
            sb.Append(indent);
            sb.AppendLine("{");
            sb.Append(indent);
            sb.AppendLine("    steps++;");

            switch (n.Node)
            {
                case AgentNode agent:
                    if (agent.MutatesWorkspace)
                    {
                        sb.Append(indent);
                        sb.AppendLine("    state.PassedGates = 0UL;");
                    }

                    sb.Append(indent);
                    sb.Append("    state.ActiveLeaves |= 1UL << ");
                    sb.Append(n.LeafIndex.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine(";");
                    sb.Append(indent);
                    sb.AppendLine("    state.Status = 0;");
                    sb.Append(indent);
                    sb.Append("    AddFx(LeafEnterFx_");
                    sb.Append(n.LeafIndex.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine(", ref singleFx, ref multiFx);");
                    break;

                case GateNode:
                case AwaitNode:
                    sb.Append(indent);
                    sb.Append("    state.ActiveLeaves |= 1UL << ");
                    sb.Append(n.LeafIndex.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine(";");
                    sb.Append(indent);
                    sb.AppendLine("    state.Status = 0;");
                    sb.Append(indent);
                    sb.Append("    AddFx(LeafEnterFx_");
                    sb.Append(n.LeafIndex.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine(", ref singleFx, ref multiFx);");
                    break;

                case SequenceNode:
                case FallbackNode:
                case SelectNode:
                case UseNode:
                    if (n.ChildIndices.Count > 0)
                    {
                        sb.Append(indent);
                        sb.Append("    EnterNode_");
                        sb.Append(n.ChildIndices[0].ToString(CultureInfo.InvariantCulture));
                        sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                    }

                    break;

                case ParallelNode:
                    string pSlot = n.ParallelSlot.ToString(CultureInfo.InvariantCulture);
                    sb.Append(indent);
                    sb.Append("    state.ParPass");
                    sb.Append(pSlot);
                    sb.AppendLine(" = 0;");
                    sb.Append(indent);
                    sb.Append("    state.ParFail");
                    sb.Append(pSlot);
                    sb.AppendLine(" = 0;");

                    if (IsDirectLeafParallel(tree, n))
                    {
                        ulong combinedMask = 0UL;
                        bool anyMutates = false;
                        for (int c = 0; c < n.ChildIndices.Count; c++)
                        {
                            LoweredNode child = tree.Nodes[n.ChildIndices[c]];
                            combinedMask |= 1UL << child.LeafIndex;
                            if (child.Node is AgentNode ag && ag.MutatesWorkspace)
                            {
                                anyMutates = true;
                            }
                        }

                        sb.Append(indent);
                        sb.Append("    steps += ");
                        sb.Append(n.ChildIndices.Count.ToString(CultureInfo.InvariantCulture));
                        sb.AppendLine(";");
                        if (anyMutates)
                        {
                            sb.Append(indent);
                            sb.AppendLine("    state.PassedGates = 0UL;");
                        }

                        sb.Append(indent);
                        sb.Append("    state.ActiveLeaves |= 0x");
                        sb.Append(combinedMask.ToString("X", CultureInfo.InvariantCulture));
                        sb.AppendLine("UL;");
                        sb.Append(indent);
                        sb.AppendLine("    state.Status = 0;");
                        sb.Append(indent);
                        sb.Append("    AddFx(ParallelEnterFx_");
                        sb.Append(pSlot);
                        sb.AppendLine(", ref singleFx, ref multiFx);");
                    }
                    else
                    {
                        foreach (int cIdx in n.ChildIndices)
                        {
                            sb.Append(indent);
                            sb.Append("    EnterNode_");
                            sb.Append(cIdx.ToString(CultureInfo.InvariantCulture));
                            sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }
                    }

                    break;

                case DirectiveNode directive:
                    if (directive.ClearPassedGates)
                    {
                        sb.Append(indent);
                        sb.AppendLine("    state.PassedGates = 0UL;");
                    }

                    if (!string.IsNullOrWhiteSpace(directive.MarkGatePassed))
                    {
                        int gi = tree.GetGateIndex(directive.MarkGatePassed!);
                        sb.Append(indent);
                        sb.Append("    state.PassedGates |= 1UL << ");
                        sb.Append(gi.ToString(CultureInfo.InvariantCulture));
                        sb.AppendLine(";");
                    }

                    EmitNextTarget(sb, indent + "    ", tree, n, directive.Then);
                    break;
            }

            sb.Append(indent);
            sb.AppendLine("}");
            sb.AppendLine();

            // ResolveNode_i
            sb.Append(indent);
            sb.Append("private static void ResolveNode_");
            sb.Append(iStr);
            sb.AppendLine("(ref MutableState state, bool succeeded, ref global::AgentSdk.BehaviorTree.BehaviorEffect[]? singleFx, ref global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multiFx, ref string[]? singleAddr, ref global::System.Collections.Generic.List<string>? multiAddr, ref int steps)");
            sb.Append(indent);
            sb.AppendLine("{");

            if (n.ParentIndex < 0)
            {
                sb.Append(indent);
                sb.AppendLine("    if (succeeded)");
                sb.Append(indent);
                sb.AppendLine("    {");
                sb.Append(indent);
                sb.AppendLine("        AddFx(CompleteEffects, ref singleFx, ref multiFx);");
                sb.Append(indent);
                sb.AppendLine("        state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("        state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("        state.Status = 2;");
                sb.Append(indent);
                sb.AppendLine("        return;");
                sb.Append(indent);
                sb.AppendLine("    }");
                sb.Append(indent);
                sb.AppendLine("    AddFx(EscalateEffects, ref singleFx, ref multiFx);");
                sb.Append(indent);
                sb.AppendLine("    state.ActiveLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("    state.ParkedLeaves = 0UL;");
                sb.Append(indent);
                sb.AppendLine("    state.Status = 3;");
            }
            else
            {
                LoweredNode parent = tree.Nodes[n.ParentIndex];
                string pIdx = parent.Index.ToString(CultureInfo.InvariantCulture);

                switch (parent.Node)
                {
                    case SequenceNode seq:
                        sb.Append(indent);
                        sb.AppendLine("    if (succeeded)");
                        sb.Append(indent);
                        sb.AppendLine("    {");
                        if (n.ChildPosition + 1 < parent.ChildIndices.Count)
                        {
                            sb.Append(indent);
                            sb.Append("        EnterNode_");
                            sb.Append(parent.ChildIndices[n.ChildPosition + 1].ToString(CultureInfo.InvariantCulture));
                            sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }
                        else
                        {
                            sb.Append(indent);
                            sb.Append("        ResolveNode_");
                            sb.Append(pIdx);
                            sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }

                        sb.Append(indent);
                        sb.AppendLine("        return;");
                        sb.Append(indent);
                        sb.AppendLine("    }");
                        if (seq.OnFail.HasValue)
                        {
                            EmitNextTarget(sb, indent + "    ", tree, parent, seq.OnFail.Value);
                        }
                        else
                        {
                            sb.Append(indent);
                            sb.Append("    ResolveNode_");
                            sb.Append(pIdx);
                            sb.AppendLine("(ref state, succeeded: false, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }

                        break;

                    case FallbackNode fb:
                        sb.Append(indent);
                        sb.AppendLine("    if (succeeded)");
                        sb.Append(indent);
                        sb.AppendLine("    {");
                        sb.Append(indent);
                        sb.Append("        ResolveNode_");
                        sb.Append(pIdx);
                        sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        sb.Append(indent);
                        sb.AppendLine("        return;");
                        sb.Append(indent);
                        sb.AppendLine("    }");
                        if (n.ChildPosition + 1 < parent.ChildIndices.Count)
                        {
                            sb.Append(indent);
                            sb.Append("    EnterNode_");
                            sb.Append(parent.ChildIndices[n.ChildPosition + 1].ToString(CultureInfo.InvariantCulture));
                            sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }
                        else if (fb.Otherwise.HasValue)
                        {
                            EmitNextTarget(sb, indent + "    ", tree, parent, fb.Otherwise.Value);
                        }
                        else
                        {
                            sb.Append(indent);
                            sb.Append("    ResolveNode_");
                            sb.Append(pIdx);
                            sb.AppendLine("(ref state, succeeded: false, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }

                        break;

                    case SelectNode:
                        sb.Append(indent);
                        sb.AppendLine("    if (succeeded)");
                        sb.Append(indent);
                        sb.AppendLine("    {");
                        sb.Append(indent);
                        sb.Append("        ResolveNode_");
                        sb.Append(pIdx);
                        sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        sb.Append(indent);
                        sb.AppendLine("        return;");
                        sb.Append(indent);
                        sb.AppendLine("    }");
                        if (n.ChildPosition + 1 < parent.ChildIndices.Count)
                        {
                            sb.Append(indent);
                            sb.Append("    EnterNode_");
                            sb.Append(parent.ChildIndices[n.ChildPosition + 1].ToString(CultureInfo.InvariantCulture));
                            sb.AppendLine("(ref state, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }
                        else
                        {
                            sb.Append(indent);
                            sb.Append("    ResolveNode_");
                            sb.Append(pIdx);
                            sb.AppendLine("(ref state, succeeded: false, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        }

                        break;

                    case UseNode:
                        sb.Append(indent);
                        sb.Append("    ResolveNode_");
                        sb.Append(pIdx);
                        sb.AppendLine("(ref state, succeeded, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
                        break;

                    case ParallelNode par:
                        EmitParallelBranchResolve(sb, indent + "    ", tree, parent, par);
                        break;
                }
            }

            sb.Append(indent);
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }

    private static void EmitParallelBranchResolve(
        StringBuilder sb,
        string indent,
        LoweredTree tree,
        LoweredNode parent,
        ParallelNode par)
    {
        string pSlot = parent.ParallelSlot.ToString(CultureInfo.InvariantCulture);
        string pIdx = parent.Index.ToString(CultureInfo.InvariantCulture);
        int branchCount = parent.ChildIndices.Count;
        int requiredQuorum = par.Join switch
        {
            ParallelJoinMode.All => branchCount,
            ParallelJoinMode.Any => 1,
            ParallelJoinMode.Quorum => par.Quorum,
            _ => branchCount,
        };
        ulong allMask = parent.SubtreeLeafMask;

        sb.Append(indent);
        sb.AppendLine("if (succeeded)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.Append("    ushort passed = ++state.ParPass");
        sb.Append(pSlot);
        sb.AppendLine(";");
        sb.Append(indent);
        sb.Append("    if (passed >= ");
        sb.Append(requiredQuorum.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine(")");
        sb.Append(indent);
        sb.AppendLine("    {");
        EmitCancelSiblings(sb, indent + "        ", tree, allMask);
        sb.Append(indent);
        sb.Append("        state.ParPass");
        sb.Append(pSlot);
        sb.AppendLine(" = 0;");
        sb.Append(indent);
        sb.Append("        state.ParFail");
        sb.Append(pSlot);
        sb.AppendLine(" = 0;");
        sb.Append(indent);
        sb.Append("        state.ActiveLeaves &= ~0x");
        sb.Append(allMask.ToString("X", CultureInfo.InvariantCulture));
        sb.AppendLine("UL;");
        sb.Append(indent);
        sb.Append("        ResolveNode_");
        sb.Append(pIdx);
        sb.AppendLine("(ref state, succeeded: true, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.Append(indent);
        sb.AppendLine("else");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.Append("    ushort failed = ++state.ParFail");
        sb.Append(pSlot);
        sb.AppendLine(";");
        int maxAllowedFails = branchCount - requiredQuorum;
        sb.Append(indent);
        sb.Append("    if (failed > ");
        sb.Append(maxAllowedFails.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine(")");
        sb.Append(indent);
        sb.AppendLine("    {");
        EmitCancelSiblings(sb, indent + "        ", tree, allMask);
        sb.Append(indent);
        sb.Append("        state.ParPass");
        sb.Append(pSlot);
        sb.AppendLine(" = 0;");
        sb.Append(indent);
        sb.Append("        state.ParFail");
        sb.Append(pSlot);
        sb.AppendLine(" = 0;");
        sb.Append(indent);
        sb.Append("        state.ActiveLeaves &= ~0x");
        sb.Append(allMask.ToString("X", CultureInfo.InvariantCulture));
        sb.AppendLine("UL;");
        if (!string.IsNullOrWhiteSpace(par.SpendOnFail) && parent.VisibleCounts.TryGetValue(par.SpendOnFail!, out int parSpendSlot))
        {
            LoweredCountSlot slot = tree.CountSlots[parSpendSlot];
            string sStr = parSpendSlot.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        if (state.Count");
            sb.Append(sStr);
            sb.Append(" >= ");
            sb.Append(slot.Cap.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(")");
            sb.Append(indent);
            sb.AppendLine("        {");
            EmitNextTarget(sb, indent + "            ", tree, parent, slot.Exhausted);
            sb.Append(indent);
            sb.AppendLine("            return;");
            sb.Append(indent);
            sb.AppendLine("        }");
            sb.Append(indent);
            sb.Append("        state.Count");
            sb.Append(sStr);
            sb.AppendLine("++;");
        }

        if (par.OnFail.HasValue)
        {
            EmitNextTarget(sb, indent + "        ", tree, parent, par.OnFail.Value);
        }
        else
        {
            sb.Append(indent);
            sb.Append("        ResolveNode_");
            sb.Append(pIdx);
            sb.AppendLine("(ref state, succeeded: false, ref singleFx, ref multiFx, ref singleAddr, ref multiAddr, ref steps);");
        }

        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("}");
    }

    private static void EmitCancelSiblings(StringBuilder sb, string indent, LoweredTree tree, ulong mask)
    {
        for (int i = 0; i < tree.Leaves.Count; i++)
        {
            if ((mask & (1UL << i)) != 0UL && tree.Leaves[i].Node is AgentNode)
            {
                string iStr = i.ToString(CultureInfo.InvariantCulture);
                sb.Append(indent);
                sb.Append("if ((state.ActiveLeaves & (1UL << ");
                sb.Append(iStr);
                sb.AppendLine(")) != 0UL)");
                sb.Append(indent);
                sb.AppendLine("{");
                sb.Append(indent);
                sb.Append("    AddFx(LeafCancelFx_");
                sb.Append(iStr);
                sb.AppendLine(", ref singleFx, ref multiFx);");
                sb.Append(indent);
                sb.AppendLine("}");
            }
        }
    }

    private static void EmitAppendHelpers(StringBuilder sb, string indent)
    {
        sb.Append(indent);
        sb.AppendLine("private static void AddFx(global::AgentSdk.BehaviorTree.BehaviorEffect[] items, ref global::AgentSdk.BehaviorTree.BehaviorEffect[]? single, ref global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multi)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    if (multi is not null)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        multi.AddRange(items);");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    else if (single is null)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        single = items;");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    else");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        multi = new global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>(single.Length + items.Length);");
        sb.Append(indent);
        sb.AppendLine("        multi.AddRange(single);");
        sb.Append(indent);
        sb.AppendLine("        multi.AddRange(items);");
        sb.Append(indent);
        sb.AppendLine("        single = null;");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("private static void AddAddr(string[] items, ref string[]? single, ref global::System.Collections.Generic.List<string>? multi)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    if (multi is not null)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        multi.AddRange(items);");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    else if (single is null)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        single = items;");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    else");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        multi = new global::System.Collections.Generic.List<string>(single.Length + items.Length);");
        sb.Append(indent);
        sb.AppendLine("        multi.AddRange(single);");
        sb.Append(indent);
        sb.AppendLine("        multi.AddRange(items);");
        sb.Append(indent);
        sb.AppendLine("        single = null;");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("private static global::AgentSdk.BehaviorTree.BehaviorStepResult<GeneratedState> BuildResult(in GeneratedState state, global::AgentSdk.BehaviorTree.BehaviorEffect[]? singleFx, global::System.Collections.Generic.List<global::AgentSdk.BehaviorTree.BehaviorEffect>? multiFx, string[]? singleAddr, global::System.Collections.Generic.List<string>? multiAddr, int steps)");
        sb.Append(indent);
        sb.AppendLine("    => new(state, multiFx is not null ? multiFx : (singleFx ?? EmptyEffects), multiAddr is not null ? multiAddr : (singleAddr ?? EmptyAddresses), steps);");
        sb.AppendLine();
    }

    private static void EmitCountHelpers(StringBuilder sb, string indent, LoweredTree tree)
    {
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("private static ushort GetCount_");
            sb.Append(s);
            sb.Append("(in MutableState st) => st.Count");
            sb.Append(s);
            sb.AppendLine(";");
        }

        if (tree.CountSlots.Count > 0)
        {
            sb.AppendLine();
        }
    }

    private static void EmitStateSerialization(StringBuilder sb, string indent, LoweredTree tree)
    {
        // Worst-case JSON char count:
        // {"a":<20>,"p":<20>,"g":<20>,"o":<20>,"b":<31>,"s":<3>,"ar":<20>,"cN":<5>,"ppN":<5>,"pfN":<5>}
        int maxChars = 128 + (tree.HasOnce ? 28 : 0) + (tree.HasArtifacts ? 28 : 0) +
                       (tree.CountSlots.Count * 14) + (tree.ParallelSlots.Count * 28);
        bool useStack = maxChars <= 512;

        sb.Append(indent);
        sb.AppendLine("public static string SerializeState(in GeneratedState state)");
        sb.Append(indent);
        sb.AppendLine("{");
        if (useStack)
        {
            sb.Append(indent);
            sb.AppendLine("    global::System.Span<char> buf = stackalloc char[512];");
            sb.Append(indent);
            sb.AppendLine("    int pos = 0;");
        }
        else
        {
            sb.Append(indent);
            sb.Append("    char[] rented = global::System.Buffers.ArrayPool<char>.Shared.Rent(");
            sb.Append(maxChars.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(");");
            sb.Append(indent);
            sb.AppendLine("    try");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        global::System.Span<char> buf = rented;");
            sb.Append(indent);
            sb.AppendLine("        int pos = 0;");
        }

        string bi = useStack ? indent + "    " : indent + "        ";
        static void EmitAppendLiteral(StringBuilder builder, string pad, string literal)
        {
            builder.Append(pad);
            builder.Append("global::System.MemoryExtensions.AsSpan(");
            builder.Append(ToCSharpLiteral(literal));
            builder.AppendLine(").CopyTo(buf.Slice(pos));");
            builder.Append(pad);
            builder.Append("pos += ");
            builder.Append(literal.Length.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine(";");
        }

        // To avoid duplicate local variable w, reuse a single `int w;`
        sb.Append(bi);
        sb.AppendLine("int w;");

        static void EmitField(StringBuilder builder, string pad, string prefix, string expr)
        {
            EmitAppendLiteral(builder, pad, prefix);
            builder.Append(pad);
            builder.Append(expr);
            builder.AppendLine(".TryFormat(buf.Slice(pos), out w, default, global::System.Globalization.CultureInfo.InvariantCulture);");
            builder.Append(pad);
            builder.AppendLine("pos += w;");
        }

        EmitField(sb, bi, "{\"a\":", "state.ActiveLeaves");
        EmitField(sb, bi, ",\"p\":", "state.ParkedLeaves");
        EmitField(sb, bi, ",\"g\":", "state.PassedGates");
        if (tree.HasOnce)
        {
            EmitField(sb, bi, ",\"o\":", "state.FiredOnce");
        }

        if (tree.HasArtifacts)
        {
            EmitField(sb, bi, ",\"ar\":", "state.PresentArtifacts");
        }

        EmitField(sb, bi, ",\"b\":", "state.RemainingBudgetUsd");
        EmitField(sb, bi, ",\"s\":", "state.Status");

        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            EmitField(sb, bi, $",\"c{s}\":", $"state.Count{s}");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string s = i.ToString(CultureInfo.InvariantCulture);
            EmitField(sb, bi, $",\"pp{s}\":", $"state.ParPass{s}");
            EmitField(sb, bi, $",\"pf{s}\":", $"state.ParFail{s}");
        }

        sb.Append(bi);
        sb.AppendLine("buf[pos++] = '}';");
        sb.Append(bi);
        sb.AppendLine("return new string(buf.Slice(0, pos));");

        if (!useStack)
        {
            sb.Append(indent);
            sb.AppendLine("    }");
            sb.Append(indent);
            sb.AppendLine("    finally");
            sb.Append(indent);
            sb.AppendLine("    {");
            sb.Append(indent);
            sb.AppendLine("        global::System.Buffers.ArrayPool<char>.Shared.Return(rented);");
            sb.Append(indent);
            sb.AppendLine("    }");
        }

        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // Zero-alloc UTF-8 ReadOnlySpan<byte> overload
        sb.Append(indent);
        sb.AppendLine("public static GeneratedState DeserializeState(global::System.ReadOnlySpan<byte> utf8Json)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    MutableState st = default;");
        sb.Append(indent);
        sb.AppendLine("    global::System.Text.Json.Utf8JsonReader r = new(utf8Json);");
        sb.Append(indent);
        sb.AppendLine("    while (r.Read())");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        if (r.TokenType != global::System.Text.Json.JsonTokenType.PropertyName) continue;");
        sb.Append(indent);
        sb.AppendLine("        if (r.ValueTextEquals(\"a\"u8)) { if (!r.Read()) break; st.ActiveLeaves = r.GetUInt64(); }");
        sb.Append(indent);
        sb.AppendLine("        else if (r.ValueTextEquals(\"p\"u8)) { if (!r.Read()) break; st.ParkedLeaves = r.GetUInt64(); }");
        sb.Append(indent);
        sb.AppendLine("        else if (r.ValueTextEquals(\"g\"u8)) { if (!r.Read()) break; st.PassedGates = r.GetUInt64(); }");
        if (tree.HasOnce)
        {
            sb.Append(indent);
            sb.AppendLine("        else if (r.ValueTextEquals(\"o\"u8)) { if (!r.Read()) break; st.FiredOnce = r.GetUInt64(); }");
        }

        if (tree.HasArtifacts)
        {
            sb.Append(indent);
            sb.AppendLine("        else if (r.ValueTextEquals(\"ar\"u8)) { if (!r.Read()) break; st.PresentArtifacts = r.GetUInt64(); }");
        }

        sb.Append(indent);
        sb.AppendLine("        else if (r.ValueTextEquals(\"b\"u8)) { if (!r.Read()) break; st.RemainingBudgetUsd = r.GetDecimal(); }");
        sb.Append(indent);
        sb.AppendLine("        else if (r.ValueTextEquals(\"s\"u8)) { if (!r.Read()) break; st.Status = r.GetByte(); }");
        for (int i = 0; i < tree.CountSlots.Count; i++)
        {
            string idx = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        else if (r.ValueTextEquals(\"c");
            sb.Append(idx);
            sb.Append("\"u8)) { if (!r.Read()) break; st.Count");
            sb.Append(idx);
            sb.AppendLine(" = r.GetUInt16(); }");
        }

        for (int i = 0; i < tree.ParallelSlots.Count; i++)
        {
            string idx = i.ToString(CultureInfo.InvariantCulture);
            sb.Append(indent);
            sb.Append("        else if (r.ValueTextEquals(\"pp");
            sb.Append(idx);
            sb.Append("\"u8)) { if (!r.Read()) break; st.ParPass");
            sb.Append(idx);
            sb.AppendLine(" = r.GetUInt16(); }");
            sb.Append(indent);
            sb.Append("        else if (r.ValueTextEquals(\"pf");
            sb.Append(idx);
            sb.Append("\"u8)) { if (!r.Read()) break; st.ParFail");
            sb.Append(idx);
            sb.AppendLine(" = r.GetUInt16(); }");
        }

        sb.Append(indent);
        sb.AppendLine("        else { if (!r.Read()) break; r.Skip(); }");

        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    return st.ToGeneratedState();");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        // String overload using bounded stackalloc byte[512] / ArrayPool<byte>.Shared
        sb.Append(indent);
        sb.AppendLine("public static GeneratedState DeserializeState(string json)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    int maxBytes = global::System.Text.Encoding.UTF8.GetMaxByteCount(json.Length);");
        sb.Append(indent);
        sb.AppendLine("    if (maxBytes <= 512)");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        global::System.Span<byte> buf = stackalloc byte[512];");
        sb.Append(indent);
        sb.AppendLine("        int written = global::System.Text.Encoding.UTF8.GetBytes(global::System.MemoryExtensions.AsSpan(json), buf);");
        sb.Append(indent);
        sb.AppendLine("        return DeserializeState(buf.Slice(0, written));");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    byte[] rented = global::System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);");
        sb.Append(indent);
        sb.AppendLine("    try");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        int written = global::System.Text.Encoding.UTF8.GetBytes(global::System.MemoryExtensions.AsSpan(json), rented);");
        sb.Append(indent);
        sb.AppendLine("        return DeserializeState(global::System.MemoryExtensions.AsSpan(rented, 0, written));");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("    finally");
        sb.Append(indent);
        sb.AppendLine("    {");
        sb.Append(indent);
        sb.AppendLine("        global::System.Buffers.ArrayPool<byte>.Shared.Return(rented);");
        sb.Append(indent);
        sb.AppendLine("    }");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitInputSerialization(StringBuilder sb, string indent)
    {
        sb.Append(indent);
        sb.AppendLine("public static string SerializeInput(global::AgentSdk.BehaviorTree.BehaviorInput input)");
        sb.Append(indent);
        sb.AppendLine("    => global::AgentSdk.BehaviorTree.BehaviorJsonSerializer.SerializeInput(input);");
        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("public static global::AgentSdk.BehaviorTree.BehaviorInput DeserializeInput(string json)");
        sb.Append(indent);
        sb.AppendLine("    => global::AgentSdk.BehaviorTree.BehaviorJsonSerializer.DeserializeInput(json);");
        sb.AppendLine();
    }

    private static void EmitExplicitIRunReducer(StringBuilder sb, string indent, bool isEngineBacked)
    {
        sb.Append(indent);
        sb.AppendLine("string global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.FlowId => FlowId;");
        sb.Append(indent);
        sb.AppendLine("string global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.FlowVersion => FlowVersion;");
        sb.Append(indent);
        sb.AppendLine("string global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.FlowHash => FlowHash;");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("(GeneratedState State, global::System.Collections.Generic.IReadOnlyList<global::AgentSdk.BehaviorTree.BehaviorEffect> Effects) global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.Start(decimal initialBudgetUsd, global::System.Collections.Generic.IReadOnlyDictionary<string, string>? initialVariables)");
        if (isEngineBacked)
        {
            sb.Append(indent);
            sb.AppendLine("{");
            sb.Append(indent);
            sb.AppendLine("    (global::AgentSdk.BehaviorTree.BehaviorState st, global::System.Collections.Generic.IReadOnlyList<global::AgentSdk.BehaviorTree.BehaviorEffect> fx) = s_engine.Start(s_definition, initialBudgetUsd, initialVariables);");
            sb.Append(indent);
            sb.AppendLine("    return (new GeneratedState(st), fx);");
            sb.Append(indent);
            sb.AppendLine("}");
        }
        else
        {
            sb.Append(indent);
            sb.AppendLine("    => StartStruct(initialBudgetUsd);");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("global::AgentSdk.BehaviorTree.BehaviorStepResult<GeneratedState> global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.Step(GeneratedState currentState, global::AgentSdk.BehaviorTree.BehaviorInput input)");
        if (isEngineBacked)
        {
            sb.Append(indent);
            sb.AppendLine("{");
            sb.Append(indent);
            sb.AppendLine("    global::AgentSdk.BehaviorTree.BehaviorStepResult<global::AgentSdk.BehaviorTree.BehaviorState> res = s_engine.Step(s_definition, currentState.Value, input);");
            sb.Append(indent);
            sb.AppendLine("    return new(new GeneratedState(res.NextState), res.Effects, res.FiredAddresses, res.StepsSpent, res.WasRejected, res.RejectionReason);");
            sb.Append(indent);
            sb.AppendLine("}");
        }
        else
        {
            sb.Append(indent);
            sb.AppendLine("    => StepStruct(in currentState, input);");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine(isEngineBacked
            ? "string global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.SerializeState(GeneratedState state) => SerializeState(state);"
            : "string global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.SerializeState(GeneratedState state) => SerializeState(in state);");
        sb.Append(indent);
        sb.AppendLine("GeneratedState global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.DeserializeState(string json) => DeserializeState(json);");
        sb.Append(indent);
        sb.AppendLine("string global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.SerializeInput(global::AgentSdk.BehaviorTree.BehaviorInput input) => SerializeInput(input);");
        sb.Append(indent);
        sb.AppendLine("global::AgentSdk.BehaviorTree.BehaviorInput global::AgentSdk.BehaviorTree.IRunReducer<GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>.DeserializeInput(string json) => DeserializeInput(json);");
    }

    // ---- Pipeline 1 engine-delegating fallback emitter (>64 leaves/gates or dynamic guards) ----

    private static string EmitEngineDelegatingFlow(
        FlowTargetInfo target,
        BehaviorTreeDefinition def,
        string rawJson,
        string flowHash,
        string blueprint)
    {
        StringBuilder sb = new(2048);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        sb.AppendLine();

        string indent = BeginTypeWrapper(sb, target, blueprint, implementsReducer: true);

        sb.Append(indent);
        sb.Append("public const string FlowId = ");
        sb.Append(ToCSharpLiteral(def.Id));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string FlowVersion = ");
        sb.Append(ToCSharpLiteral(def.Version));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string FlowHash = ");
        sb.Append(ToCSharpLiteral(flowHash));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string Blueprint = ");
        sb.Append(ToCSharpLiteral(blueprint));
        sb.AppendLine(";");

        sb.Append(indent);
        sb.Append("public const string DefinitionJson = ");
        sb.Append(ToCSharpLiteral(rawJson));
        sb.AppendLine(";");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("private static readonly global::AgentSdk.BehaviorTree.BehaviorTreeDefinition s_definition = global::AgentSdk.BehaviorTree.BehaviorJsonSerializer.DeserializeDefinition(DefinitionJson);");
        sb.Append(indent);
        sb.AppendLine("private static readonly global::AgentSdk.BehaviorTree.BehaviorTreeEngine s_engine = new();");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("public readonly struct GeneratedState(global::AgentSdk.BehaviorTree.BehaviorState value)");
        sb.Append(indent);
        sb.AppendLine("{");
        sb.Append(indent);
        sb.AppendLine("    public readonly global::AgentSdk.BehaviorTree.BehaviorState Value = value;");
        sb.Append(indent);
        sb.AppendLine("}");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("public static global::AgentSdk.BehaviorTree.BehaviorTreeDefinition GetDefinition() => s_definition;");
        sb.AppendLine();

        sb.Append(indent);
        sb.AppendLine("public static string SerializeState(GeneratedState state) => global::AgentSdk.BehaviorTree.BehaviorJsonSerializer.SerializeState(state.Value);");
        sb.Append(indent);
        sb.AppendLine("public static GeneratedState DeserializeState(string json) => new(global::AgentSdk.BehaviorTree.BehaviorJsonSerializer.DeserializeState(json));");
        EmitInputSerialization(sb, indent);
        EmitExplicitIRunReducer(sb, indent, isEngineBacked: true);

        EndTypeWrapper(sb, target);
        return sb.ToString();
    }

    // ---- Pipeline 2: [BehaviorLeafHandler("payload.type")] ----

    private static LeafHandlerInfo? ExtractLeafHandler(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetNode is not MethodDeclarationSyntax methodSyntax ||
            context.TargetSymbol is not IMethodSymbol methodSymbol ||
            methodSymbol.ContainingType is not INamedTypeSymbol containingType)
        {
            return null;
        }

        AttributeData? attr = null;
        foreach (AttributeData a in context.Attributes)
        {
            if (string.Equals(a.AttributeClass?.ToDisplayString(), LeafHandlerAttrName, StringComparison.Ordinal))
            {
                attr = a;
                break;
            }
        }

        if (attr is null)
        {
            return null;
        }

        string? payloadType = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s
            ? s
            : null;
        Location loc = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? methodSyntax.Identifier.GetLocation();

        bool takesJson = false;
        bool takesCt = false;
        bool validParams = true;

        foreach (IParameterSymbol param in methodSymbol.Parameters)
        {
            string typeName = param.Type.ToDisplayString();
            if (string.Equals(typeName, "System.Text.Json.JsonElement", StringComparison.Ordinal) && !takesJson)
            {
                takesJson = true;
            }
            else if (string.Equals(typeName, "System.Threading.CancellationToken", StringComparison.Ordinal) && !takesCt)
            {
                takesCt = true;
            }
            else
            {
                validParams = false;
            }
        }

        string returnType = methodSymbol.ReturnType.ToDisplayString();
        bool returnsTask = string.Equals(returnType, "System.Threading.Tasks.Task", StringComparison.Ordinal) ||
                           returnType.StartsWith("System.Threading.Tasks.Task<", StringComparison.Ordinal);

        List<ContainingTypeSpec> parents = new();
        for (INamedTypeSymbol? parent = containingType.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            parents.Add(new ContainingTypeSpec(parent.Name, GetTypeKeyword(parent), IsTypePartial(parent)));
        }

        parents.Reverse();

        string? ns = containingType.ContainingNamespace.IsGlobalNamespace
            ? null
            : containingType.ContainingNamespace.ToDisplayString();

        return new LeafHandlerInfo(
            HintName: BuildHintName(containingType),
            Namespace: ns,
            ContainingTypes: parents.ToImmutableArray(),
            ContainingTypeName: containingType.Name,
            ContainingTypeKeyword: GetTypeKeyword(containingType),
            ContainingTypeAccessibility: GetAccessibilityKeyword(containingType.DeclaredAccessibility),
            ContainingTypeIsPartial: IsTypePartial(containingType),
            MethodName: methodSymbol.Name,
            IsStatic: methodSymbol.IsStatic,
            PayloadType: payloadType,
            TakesJsonElement: takesJson,
            TakesCancellationToken: takesCt,
            HasValidSignature: validParams && returnsTask,
            Location: loc);
    }

    private static void EmitLeafHandlers(SourceProductionContext spc, ImmutableArray<LeafHandlerInfo?> rawHandlers)
    {
        Dictionary<string, List<LeafHandlerInfo>> byType = new(StringComparer.Ordinal);
        foreach (LeafHandlerInfo? h in rawHandlers)
        {
            if (h is null)
            {
                continue;
            }

            if (!byType.TryGetValue(h.HintName, out List<LeafHandlerInfo>? list))
            {
                list = new List<LeafHandlerInfo>();
                byType[h.HintName] = list;
            }

            list.Add(h);
        }

        foreach (KeyValuePair<string, List<LeafHandlerInfo>> kvp in byType)
        {
            List<LeafHandlerInfo> handlers = kvp.Value;
            LeafHandlerInfo first = handlers[0];

            if (!first.ContainingTypeIsPartial)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    s_leafHandlerError,
                    first.Location,
                    $"Type '{first.ContainingTypeName}' containing [BehaviorLeafHandler] methods must be declared partial."));
                continue;
            }

            bool hasError = false;
            HashSet<string> seenPayloadTypes = new(StringComparer.Ordinal);
            foreach (LeafHandlerInfo h in handlers)
            {
                if (string.IsNullOrWhiteSpace(h.PayloadType))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        s_leafHandlerError,
                        h.Location,
                        $"[BehaviorLeafHandler] on '{h.MethodName}' requires a non-empty payload type."));
                    hasError = true;
                    continue;
                }

                if (!seenPayloadTypes.Add(h.PayloadType!))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        s_leafHandlerError,
                        h.Location,
                        $"Duplicate [BehaviorLeafHandler] payload type '{h.PayloadType}' on '{h.ContainingTypeName}'."));
                    hasError = true;
                    continue;
                }

                if (!h.HasValidSignature)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        s_leafHandlerError,
                        h.Location,
                        $"Method '{h.MethodName}' must return Task or Task<T> and accept only optional (JsonElement, CancellationToken) parameters."));
                    hasError = true;
                }
            }

            if (hasError)
            {
                continue;
            }

            bool allStatic = true;
            foreach (LeafHandlerInfo h in handlers)
            {
                if (!h.IsStatic)
                {
                    allStatic = false;
                    break;
                }
            }

            StringBuilder sb = new(1024);
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("#pragma warning disable CS1591");
            sb.AppendLine();

            FlowTargetInfo wrapper = new(
                first.HintName,
                first.Namespace,
                first.ContainingTypes,
                first.ContainingTypeName,
                first.ContainingTypeKeyword,
                first.ContainingTypeAccessibility,
                IsPartial: true,
                JsonOrPath: null,
                first.Location);

            string indent = BeginTypeWrapper(sb, wrapper, blueprint: null, implementsReducer: false);

            sb.Append(indent);
            sb.Append(string.Equals(first.ContainingTypeAccessibility, "public", StringComparison.Ordinal) ? "public " : "internal ");
            if (allStatic)
            {
                sb.Append("static ");
            }

            sb.AppendLine("async global::System.Threading.Tasks.Task<bool> TryDispatchLeafHandlerAsync(string payloadType, global::System.Text.Json.JsonElement payload, global::System.Threading.CancellationToken ct = default)");
            sb.Append(indent);
            sb.AppendLine("{");
            sb.Append(indent);
            sb.AppendLine("    switch (payloadType)");
            sb.Append(indent);
            sb.AppendLine("    {");

            foreach (LeafHandlerInfo h in handlers)
            {
                sb.Append(indent);
                sb.Append("        case ");
                sb.Append(ToCSharpLiteral(h.PayloadType!));
                sb.AppendLine(":");
                sb.Append(indent);
                sb.Append("            await ");
                sb.Append(h.MethodName);
                sb.Append('(');
                if (h.TakesJsonElement && h.TakesCancellationToken)
                {
                    sb.Append("payload, ct");
                }
                else if (h.TakesJsonElement)
                {
                    sb.Append("payload");
                }
                else if (h.TakesCancellationToken)
                {
                    sb.Append("ct");
                }

                sb.AppendLine(").ConfigureAwait(false);");
                sb.Append(indent);
                sb.AppendLine("            return true;");
            }

            sb.Append(indent);
            sb.AppendLine("        default:");
            sb.Append(indent);
            sb.AppendLine("            return false;");
            sb.Append(indent);
            sb.AppendLine("    }");
            sb.Append(indent);
            sb.AppendLine("}");

            EndTypeWrapper(sb, wrapper);
            spc.AddSource($"{first.HintName}.LeafHandlers.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
        }
    }

    // ---- Shared formatting & type-wrapper helpers ----

    private static string BeginTypeWrapper(StringBuilder sb, FlowTargetInfo target, string? blueprint, bool implementsReducer)
    {
        if (target.Namespace is not null)
        {
            sb.Append("namespace ");
            sb.Append(target.Namespace);
            sb.AppendLine(";");
            sb.AppendLine();
        }

        string indent = string.Empty;
        foreach (ContainingTypeSpec parent in target.ContainingTypes)
        {
            sb.Append(indent);
            sb.Append("partial ");
            sb.Append(parent.KindKeyword);
            sb.Append(' ');
            sb.AppendLine(parent.Name);
            sb.Append(indent);
            sb.AppendLine("{");
            indent += "    ";
        }

        if (blueprint is not null)
        {
            sb.Append(indent);
            sb.AppendLine("/// <remarks>");
            sb.Append(indent);
            sb.AppendLine("/// <code language=\"text\">");
            foreach (string line in blueprint.Split('\n'))
            {
                sb.Append(indent);
                sb.Append("/// ");
                sb.AppendLine(EscapeXml(line));
            }

            sb.Append(indent);
            sb.AppendLine("/// </code>");
            sb.Append(indent);
            sb.AppendLine("/// </remarks>");
        }

        sb.Append(indent);
        sb.Append("[global::System.CodeDom.Compiler.GeneratedCode(\"AgentSdk.BehaviorTree.SourceGenerator\", \"");
        sb.Append(GeneratorVersion);
        sb.AppendLine("\")]");

        sb.Append(indent);
        sb.Append(target.Accessibility);
        sb.Append(" partial ");
        sb.Append(target.TypeKeyword);
        sb.Append(' ');
        sb.Append(target.TypeName);
        if (implementsReducer)
        {
            sb.Append(" : global::AgentSdk.BehaviorTree.IRunReducer<");
            sb.Append(target.TypeName);
            sb.Append(".GeneratedState, global::AgentSdk.BehaviorTree.BehaviorInput>");
        }

        sb.AppendLine();
        sb.Append(indent);
        sb.AppendLine("{");
        return indent + "    ";
    }

    private static void EndTypeWrapper(StringBuilder sb, FlowTargetInfo target)
    {
        for (int i = target.ContainingTypes.Length; i >= 0; i--)
        {
            sb.Append(' ', i * 4);
            sb.AppendLine("}");
        }
    }

    private static string BuildHintName(INamedTypeSymbol type)
    {
        string raw = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (raw.StartsWith("global::", StringComparison.Ordinal))
        {
            raw = raw.Substring("global::".Length);
        }

        StringBuilder sb = new(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '_' ? c : '_');
        }

        return sb.ToString();
    }

    private static string GetTypeKeyword(INamedTypeSymbol type)
    {
        if (type.IsRecord)
        {
            return type.TypeKind == TypeKind.Struct ? "record struct" : "record";
        }

        return type.TypeKind == TypeKind.Struct ? "struct" : "class";
    }

    private static string GetAccessibilityKeyword(Accessibility accessibility) => accessibility.ToString() switch
    {
        "Public" => "public",
        "Internal" => "internal",
        "Protected" => "protected",
        "ProtectedOrInternal" => "protected internal",
        "ProtectedAndInternal" => "private protected",
        "Private" => "private",
        _ => "internal",
    };

    private static bool IsTypePartial(INamedTypeSymbol symbol)
    {
        foreach (SyntaxReference sr in symbol.DeclaringSyntaxReferences)
        {
            if (sr.GetSyntax() is TypeDeclarationSyntax tds && tds.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static string MakeUniqueIdentifier(string raw, HashSet<string> used, string fallback)
    {
        StringBuilder sb = new(raw.Length);
        bool capitalizeNext = true;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                if (sb.Length == 0 && char.IsDigit(c))
                {
                    sb.Append('_');
                }

                sb.Append(capitalizeNext && char.IsLetter(c) ? char.ToUpperInvariant(c) : c);
                capitalizeNext = false;
            }
            else
            {
                capitalizeNext = true;
            }
        }

        string candidate = sb.Length > 0 ? sb.ToString() : fallback;
        if (used.Add(candidate))
        {
            return candidate;
        }

        int n = 2;
        while (!used.Add($"{candidate}_{n}"))
        {
            n++;
        }

        return $"{candidate}_{n}";
    }

    private static string ToCSharpLiteral(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (char.IsControl(c))
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static string EscapeXml(string line) =>
        line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // ---- Internal models ----

    private sealed record AdditionalFlowFile(string Path, string? Content);

    private sealed record ContainingTypeSpec(string Name, string KindKeyword, bool IsPartial);

    private sealed record FlowTargetInfo(
        string HintName,
        string? Namespace,
        ImmutableArray<ContainingTypeSpec> ContainingTypes,
        string TypeName,
        string TypeKeyword,
        string Accessibility,
        bool IsPartial,
        string? JsonOrPath,
        Location Location);

    private sealed record LeafHandlerInfo(
        string HintName,
        string? Namespace,
        ImmutableArray<ContainingTypeSpec> ContainingTypes,
        string ContainingTypeName,
        string ContainingTypeKeyword,
        string ContainingTypeAccessibility,
        bool ContainingTypeIsPartial,
        string MethodName,
        bool IsStatic,
        string? PayloadType,
        bool TakesJsonElement,
        bool TakesCancellationToken,
        bool HasValidSignature,
        Location Location);

    private sealed class LoweredTree
    {
        private readonly Dictionary<string, int> _cueMap = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _gateMap = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _artifactMap = new(StringComparer.Ordinal);

        public LoweredTree(BehaviorTreeDefinition definition)
        {
            Definition = definition;
        }

        public BehaviorTreeDefinition Definition { get; }

        public int RootNodeIdx { get; set; }

        public List<LoweredNode> Nodes { get; } = new();

        public List<LoweredNode> Leaves { get; } = new();

        public List<string> Gates { get; } = new();

        public List<string> Artifacts { get; } = new();

        public Dictionary<string, int> ArtifactIndices => _artifactMap;

        public bool HasArtifacts => Artifacts.Count > 0;

        public List<string> Cues { get; } = new();

        public List<LoweredCountSlot> CountSlots { get; } = new();

        public List<LoweredParallelSlot> ParallelSlots { get; } = new();

        public List<LoweredRule> RootReflexes { get; } = new();

        public Dictionary<string, int> JumpTargetNodes { get; } = new(StringComparer.Ordinal);

        public int OnceCount { get; set; }

        public bool HasOnce => OnceCount > 0;

        public int RegisterCue(string cue)
        {
            if (_cueMap.TryGetValue(cue, out int id))
            {
                return id;
            }

            id = Cues.Count + 1;
            Cues.Add(cue);
            _cueMap[cue] = id;
            return id;
        }

        public int GetCueId(string cue) => _cueMap.TryGetValue(cue, out int id) ? id : 0;

        public int RegisterGate(string gate)
        {
            if (_gateMap.TryGetValue(gate, out int idx))
            {
                return idx;
            }

            idx = Gates.Count;
            Gates.Add(gate);
            _gateMap[gate] = idx;
            return idx;
        }

        public int GetGateIndex(string gate) => _gateMap.TryGetValue(gate, out int idx) ? idx : -1;

        public int RegisterArtifact(string artifact)
        {
            if (_artifactMap.TryGetValue(artifact, out int idx))
            {
                return idx;
            }

            idx = Artifacts.Count;
            Artifacts.Add(artifact);
            _artifactMap[artifact] = idx;
            return idx;
        }

        public int GetArtifactIndex(string artifact) => _artifactMap.TryGetValue(artifact, out int idx) ? idx : -1;
    }

    private sealed class LoweredNode
    {
        public LoweredNode(int index, BehaviorNode node, int parentIndex, int childPosition, string address)
        {
            Index = index;
            Node = node;
            ParentIndex = parentIndex;
            ChildPosition = childPosition;
            Address = address;
        }

        public int Index { get; }

        public BehaviorNode Node { get; }

        public int ParentIndex { get; }

        public int ChildPosition { get; }

        public string Address { get; }

        public int LeafIndex { get; set; } = -1;

        public int ParallelSlot { get; set; } = -1;

        public ulong SubtreeLeafMask { get; set; }

        public string EnumName { get; set; } = string.Empty;

        public List<int> ChildIndices { get; } = new();

        public List<int> NodeScopedCountSlots { get; } = new();

        public List<int> NodeScopedOnceBits { get; } = new();

        public List<LoweredRule> AwaitRules { get; } = new();

        public Dictionary<string, int> VisibleCounts { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed record LoweredCountSlot(
        int SlotIndex,
        string Name,
        int Cap,
        CountScope Scope,
        NextTarget Exhausted,
        string? ExhaustedReason,
        int DeclaringNodeIdx);

    private sealed record LoweredParallelSlot(
        int SlotIndex,
        ParallelJoinMode Join,
        int Quorum,
        int BranchCount);

    private sealed class LoweredRule
    {
        public LoweredRule(RuleNode rule, int ownerNodeIdx, int[] cueIds, int onceBit)
        {
            Rule = rule;
            OwnerNodeIdx = ownerNodeIdx;
            CueIds = cueIds;
            OnceBit = onceBit;
        }

        public RuleNode Rule { get; }

        public int OwnerNodeIdx { get; }

        public int[] CueIds { get; }

        public int OnceBit { get; }

        public string? LoweredGuard { get; set; }
    }
}
