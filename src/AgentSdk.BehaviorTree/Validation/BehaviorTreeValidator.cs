namespace AgentSdk.BehaviorTree;

/// <summary>
/// Whole-tree static verifier enforcing structural soundness, termination bounds,
/// compositional workspace-mutation taint, gate dominance, parallel isolation, guard syntax,
/// and single-tick step budget bounds (<c>AGBT001</c>–<c>AGBT010</c>, <c>AGBT012</c>).
/// </summary>
public static class BehaviorTreeValidator
{
    /// <summary>
    /// Validates <paramref name="definition"/> and returns all discovered problems.
    /// </summary>
    public static BehaviorValidationReport Validate(BehaviorTreeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        ValidationContext ctx = new(definition);
        CheckDefinitionLimits(ctx);

        HashSet<string> globalCounts = CollectAllDeclaredCounts(definition);
        ValidateNode(definition.Root, "root", globalCounts, new HashSet<string>(StringComparer.Ordinal), ctx);
        foreach (KeyValuePair<string, BehaviorNode> kv in definition.Nodes)
        {
            ValidateNode(kv.Value, kv.Key, globalCounts, new HashSet<string>(StringComparer.Ordinal) { kv.Key }, ctx);
        }

        CheckSyncCycles(ctx);
        CheckUnboundedLoops(ctx);
        HashSet<string> scratchRefs = new(StringComparer.Ordinal);
        CheckSequenceBackJumps(ctx.Definition.Root, "root", ctx, scratchRefs);

        Dictionary<string, int> gateIndices = new(StringComparer.Ordinal);
        scratchRefs.Clear();
        CollectAllGates(definition.Root, gateIndices, scratchRefs, definition);
        foreach (KeyValuePair<string, BehaviorNode> kv in definition.Nodes)
        {
            scratchRefs.Clear();
            CollectAllGates(kv.Value, gateIndices, scratchRefs, definition);
        }

        scratchRefs.Clear();
        if (gateIndices.Count <= 64)
        {
            _ = CheckGateDominanceMask(definition.Root, "root", 0UL, scratchRefs, gateIndices, ctx);
        }
        else
        {
            _ = CheckGateDominanceSet(definition.Root, "root", new HashSet<string>(StringComparer.Ordinal), scratchRefs, ctx);
        }

        CheckParallelSafety(ctx);

        scratchRefs.Clear();
        int maxTickSteps = ComputeMaxTickSteps(definition.Root, scratchRefs, ctx);
        if (definition.Limits.MaxStepsPerTick > 0 && maxTickSteps > definition.Limits.MaxStepsPerTick)
        {
            ctx.Add(
                "AGBT010",
                "limits/maxStepsPerTick",
                $"Static worst-case single-tick step bound ({maxTickSteps}) exceeds MaxStepsPerTick ({definition.Limits.MaxStepsPerTick}).");
        }

        return new BehaviorValidationReport(ctx.Problems.Count == 0, maxTickSteps, ctx.Problems);
    }

    private static void CheckDefinitionLimits(ValidationContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.Definition.Id))
        {
            ctx.Add("AGBT001", "id", "Definition Id must not be empty.");
        }

        if (ctx.Definition.Limits.MaxStepsPerTick <= 0)
        {
            ctx.Add("AGBT001", "limits/maxStepsPerTick", "MaxStepsPerTick must be greater than zero.");
        }
    }

    private static HashSet<string> CollectAllDeclaredCounts(BehaviorTreeDefinition definition)
    {
        HashSet<string> counts = new(StringComparer.Ordinal);
        HashSet<string> visitedRefs = new(StringComparer.Ordinal);
        CollectCountsFromNode(definition.Root, counts, visitedRefs, definition);
        foreach (KeyValuePair<string, BehaviorNode> kv in definition.Nodes)
        {
            visitedRefs.Clear();
            CollectCountsFromNode(kv.Value, counts, visitedRefs, definition);
        }

        return counts;
    }

    private static void CollectCountsFromNode(
        BehaviorNode node,
        HashSet<string> counts,
        HashSet<string> visitedRefs,
        BehaviorTreeDefinition definition)
    {
        if (node.Counts is not null)
        {
            foreach (string name in node.Counts.Keys)
            {
                counts.Add(name);
            }
        }

        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.InlineNode is not null)
            {
                CollectCountsFromNode(c.InlineNode, counts, visitedRefs, definition);
            }
            else if (c.RefName is not null &&
                     visitedRefs.Add(c.RefName) &&
                     definition.Nodes.TryGetValue(c.RefName, out BehaviorNode? target))
            {
                CollectCountsFromNode(target, counts, visitedRefs, definition);
            }
        }
    }

    private static void ValidateNode(
        BehaviorNode node,
        string address,
        HashSet<string> declaredCounts,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        ValidateCountsMap(node, address, ctx);

        switch (node)
        {
            case SelectNode sel:
                ValidateCompositeChildren(sel.Children, address, "Select", declaredCounts, activeRefs, ctx);
                break;
            case FallbackNode fb:
                ValidateCompositeChildren(fb.Children, address, "Fallback", declaredCounts, activeRefs, ctx);
                ValidateOptionalTarget(fb.Otherwise, address, ctx);
                break;
            case SequenceNode seq:
                ValidateCompositeChildren(seq.Children, address, "Sequence", declaredCounts, activeRefs, ctx);
                ValidateOptionalTarget(seq.OnFail, address, ctx);
                break;
            case ParallelNode par:
                ValidateParallelNode(par, address, declaredCounts, activeRefs, ctx);
                break;
            case AgentNode agent:
                ValidateAgentNode(agent, address, declaredCounts, ctx);
                break;
            case GateNode gate:
                ValidateGateNode(gate, address, declaredCounts, ctx);
                break;
            case AwaitNode awaitNode:
                ValidateAwaitNode(awaitNode, address, declaredCounts, ctx);
                break;
            case RuleNode rule:
                ValidateRuleNode(rule, address, declaredCounts, ctx);
                break;
            case UseNode use:
                ValidateUseNode(use, address, ctx);
                break;
            case DirectiveNode dir:
                ValidateDirectiveNode(dir, address, declaredCounts, ctx);
                break;
        }
    }

    private static void ValidateCountsMap(BehaviorNode node, string address, ValidationContext ctx)
    {
        if (node.Counts is null)
        {
            return;
        }

        foreach (KeyValuePair<string, BehaviorCountSpec> kv in node.Counts)
        {
            if (kv.Value.Cap <= 0)
            {
                ctx.Add("AGBT001", $"{address}/counts/{kv.Key}", $"Count '{kv.Key}' cap must be >= 1 (got {kv.Value.Cap}).");
            }

            ValidateOptionalTarget(kv.Value.Exhausted, $"{address}/counts/{kv.Key}", ctx);
        }
    }

    private static void ValidateCompositeChildren(
        IReadOnlyList<BehaviorChild> children,
        string address,
        string kind,
        HashSet<string> declaredCounts,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        if (children.Count == 0)
        {
            ctx.Add("AGBT001", address, $"{kind} node must have at least one child.");
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            string childAddr = $"{address}/{i}";
            if (c.RefName is not null)
            {
                if (!ctx.Definition.Nodes.ContainsKey(c.RefName))
                {
                    ctx.Add("AGBT002", childAddr, $"Unknown node reference '{c.RefName}'.");
                }
            }
            else if (c.InlineNode is not null)
            {
                ValidateNode(c.InlineNode, childAddr, declaredCounts, activeRefs, ctx);
            }
            else
            {
                ctx.Add("AGBT001", childAddr, "BehaviorChild must specify either RefName or InlineNode.");
            }
        }
    }

    private static void ValidateParallelNode(
        ParallelNode par,
        string address,
        HashSet<string> declaredCounts,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        ValidateCompositeChildren(par.Children, address, "Parallel", declaredCounts, activeRefs, ctx);
        if (par.Join == ParallelJoinMode.Quorum && (par.Quorum < 1 || par.Quorum > par.Children.Count))
        {
            ctx.Add(
                "AGBT001",
                address,
                $"Parallel quorum ({par.Quorum}) must be between 1 and {par.Children.Count}.");
        }

        CheckDeclaredCount(par.SpendOnFail, address, declaredCounts, ctx);
        ValidateOptionalTarget(par.OnFail, address, ctx);
    }

    private static void ValidateAgentNode(
        AgentNode agent,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        if (string.IsNullOrWhiteSpace(agent.AgentSlug))
        {
            ctx.Add("AGBT006", address, "AgentNode AgentSlug must not be empty.");
        }

        ValidatePlacement(agent.Placement, address, ctx);
        CheckDeclaredCount(agent.SpendOnFail, address, declaredCounts, ctx);
        ValidateOptionalTarget(agent.OnFail, address, ctx);
    }

    private static void ValidateGateNode(
        GateNode gate,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        if (string.IsNullOrWhiteSpace(gate.GateName))
        {
            ctx.Add("AGBT006", address, "GateNode GateName must not be empty.");
        }

        ValidatePlacement(gate.Placement, address, ctx);
        CheckDeclaredCount(gate.SpendOnFail, address, declaredCounts, ctx);
        ValidateOptionalTarget(gate.OnFail, address, ctx);
    }

    private static void ValidatePlacement(NodePlacementSpec? placement, string address, ValidationContext ctx)
    {
        if (placement is null)
        {
            return;
        }

        if (placement.StrictTarget && placement.TargetWorkerId is null)
        {
            ctx.Add("AGBT012", $"{address}/placement", "StrictTarget requires TargetWorkerId to be specified.");
        }

        for (int i = 0; i < placement.PlacementTags.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(placement.PlacementTags[i]))
            {
                ctx.Add("AGBT012", $"{address}/placement/placementTags/{i}", "PlacementTags entries must not be empty or whitespace.");
            }
        }

        for (int i = 0; i < placement.RequiredHostCapabilities.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(placement.RequiredHostCapabilities[i]))
            {
                ctx.Add("AGBT012", $"{address}/placement/requiredHostCapabilities/{i}", "RequiredHostCapabilities entries must not be empty or whitespace.");
            }
        }
    }

    private static void ValidateAwaitNode(
        AwaitNode awaitNode,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        if (awaitNode.Branches.Count == 0 && awaitNode.Otherwise is null)
        {
            ctx.Add("AGBT006", address, "AwaitNode must declare at least one branch or an Otherwise target.");
        }

        for (int i = 0; i < awaitNode.Branches.Count; i++)
        {
            ValidateRuleNode(awaitNode.Branches[i], $"{address}#b{i}", declaredCounts, ctx);
        }

        ValidateOptionalTarget(awaitNode.Otherwise, address, ctx);
    }

    private static void ValidateRuleNode(
        RuleNode rule,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        if (rule.Spends is not null)
        {
            for (int i = 0; i < rule.Spends.Count; i++)
            {
                CheckDeclaredCount(rule.Spends[i], address, declaredCounts, ctx);
            }
        }

        if (rule.Guard is not null)
        {
            ValidateGuard(rule.Guard, address, declaredCounts, ctx);
        }

        ValidateOptionalTarget(rule.Then, address, ctx);
    }

    private static void ValidateUseNode(UseNode use, string address, ValidationContext ctx)
    {
        if (!ctx.Definition.Nodes.ContainsKey(use.Target))
        {
            ctx.Add("AGBT002", address, $"UseNode references unknown node '{use.Target}'.");
        }
    }

    private static void ValidateDirectiveNode(
        DirectiveNode dir,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        if (dir.Spends is not null)
        {
            for (int i = 0; i < dir.Spends.Count; i++)
            {
                CheckDeclaredCount(dir.Spends[i], address, declaredCounts, ctx);
            }
        }

        ValidateOptionalTarget(dir.Then, address, ctx);
    }

    private static void ValidateGuard(
        string guard,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        List<string>? undeclared = null;
        string? syntaxErr = GuardExpressionEvaluator.ValidateExpressionSinglePass(
            guard,
            declaredCounts.Contains,
            name =>
            {
                undeclared ??= [];
                undeclared.Add(name);
            });
        if (syntaxErr is not null)
        {
            ctx.Add("AGBT009", address, syntaxErr);
            return;
        }

        if (undeclared is not null)
        {
            for (int i = 0; i < undeclared.Count; i++)
            {
                ctx.Add("AGBT005", address, $"Guard references undeclared count '{undeclared[i]}'.");
            }
        }
    }

    private static void CheckDeclaredCount(
        string? countName,
        string address,
        HashSet<string> declaredCounts,
        ValidationContext ctx)
    {
        if (countName is not null && !declaredCounts.Contains(countName))
        {
            ctx.Add("AGBT005", address, $"References undeclared count '{countName}'.");
        }
    }

    private static void ValidateOptionalTarget(NextTarget? target, string address, ValidationContext ctx)
    {
        if (target is { IsNodeRef: true, TargetNodeName: { } name } &&
            !ctx.Definition.Nodes.ContainsKey(name))
        {
            ctx.Add("AGBT002", address, $"Target references unknown node '{name}'.");
        }
    }

    private static void CheckSyncCycles(ValidationContext ctx)
    {
        Dictionary<string, HashSet<string>> graph = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, BehaviorNode> kv in ctx.Definition.Nodes)
        {
            HashSet<string> edges = new(StringComparer.Ordinal);
            CollectSyncEdges(kv.Value, edges, ctx);
            graph[kv.Key] = edges;
        }

        HashSet<string> visiting = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        foreach (string name in graph.Keys)
        {
            DfsSyncCycle(name, graph, visiting, visited, ctx);
        }
    }

    private static void CollectSyncEdges(BehaviorNode node, HashSet<string> edges, ValidationContext ctx)
    {
        switch (node)
        {
            case UseNode use:
                edges.Add(use.Target);
                break;
            case DirectiveNode dir when dir.Then.IsNodeRef:
                edges.Add(dir.Then.TargetNodeName!);
                break;
            case SelectNode sel:
                AddSyncChildEdges(sel.Children, edges, ctx);
                break;
            case FallbackNode fb:
                AddSyncChildEdges(fb.Children, edges, ctx);
                break;
            case SequenceNode seq when seq.Children.Count > 0:
                AddSyncChildEdge(seq.Children[0], edges, ctx);
                break;
        }
    }

    private static void AddSyncChildEdges(
        IReadOnlyList<BehaviorChild> children,
        HashSet<string> edges,
        ValidationContext ctx)
    {
        for (int i = 0; i < children.Count; i++)
        {
            AddSyncChildEdge(children[i], edges, ctx);
        }
    }

    private static void AddSyncChildEdge(
        BehaviorChild child,
        HashSet<string> edges,
        ValidationContext ctx)
    {
        if (child.RefName is not null)
        {
            edges.Add(child.RefName);
        }
        else if (child.InlineNode is not null)
        {
            CollectSyncEdges(child.InlineNode, edges, ctx);
        }
    }

    private static void DfsSyncCycle(
        string nodeName,
        Dictionary<string, HashSet<string>> graph,
        HashSet<string> visiting,
        HashSet<string> visited,
        ValidationContext ctx)
    {
        if (visited.Contains(nodeName))
        {
            return;
        }

        if (!visiting.Add(nodeName))
        {
            ctx.Add("AGBT003", nodeName, $"Synchronous non-parking cycle detected involving '{nodeName}'.");
            return;
        }

        if (graph.TryGetValue(nodeName, out HashSet<string>? nexts))
        {
            foreach (string next in nexts)
            {
                DfsSyncCycle(next, graph, visiting, visited, ctx);
            }
        }

        visiting.Remove(nodeName);
        visited.Add(nodeName);
    }

    private static void CheckUnboundedLoops(ValidationContext ctx)
    {
        Dictionary<string, List<(string Target, bool Bounded)>> edges = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, BehaviorNode> kv in ctx.Definition.Nodes)
        {
            List<(string, bool)> list = [];
            CollectJumpEdges(kv.Value, kv.Key, list, ctx);
            edges[kv.Key] = list;
        }

        List<(string, bool)> rootList = [];
        CollectJumpEdges(ctx.Definition.Root, "root", rootList, ctx);
        edges["root"] = rootList;

        HashSet<string> reported = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        foreach (string start in edges.Keys)
        {
            visited.Clear();
            if (CanReachUnboundedCycle(start, start, edges, visited, seenUnboundedOnly: true) &&
                reported.Add(start))
            {
                ctx.Add(
                    "AGBT004",
                    start,
                    $"Unbounded retry/back-jump loop involving '{start}' is not gated by a finite count or positive budget guard.");
            }
        }
    }

    private static void CollectJumpEdges(
        BehaviorNode node,
        string ownerName,
        List<(string Target, bool Bounded)> edges,
        ValidationContext ctx)
    {
        switch (node)
        {
            case AgentNode agent:
                AddRetryOrJump(ownerName, agent.OnFail, agent.SpendOnFail is not null, edges, ctx);
                break;
            case GateNode gate:
                AddRetryOrJump(ownerName, gate.OnFail, gate.SpendOnFail is not null, edges, ctx);
                break;
            case ParallelNode par:
                AddRetryOrJump(ownerName, par.OnFail, par.SpendOnFail is not null, edges, ctx);
                CollectChildJumpEdges(par.Children, ownerName, edges, ctx);
                break;
            case SequenceNode seq:
                AddRetryOrJump(ownerName, seq.OnFail, false, edges, ctx);
                CollectChildJumpEdges(seq.Children, ownerName, edges, ctx);
                break;
            case FallbackNode fb:
                AddRetryOrJump(ownerName, fb.Otherwise, false, edges, ctx);
                CollectChildJumpEdges(fb.Children, ownerName, edges, ctx);
                break;
            case SelectNode sel:
                CollectChildJumpEdges(sel.Children, ownerName, edges, ctx);
                break;
            case AwaitNode awaitNode:
                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    RuleNode rule = awaitNode.Branches[i];
                    bool bounded = IsRuleBounded(rule);
                    AddRetryOrJump(ownerName, rule.Then, bounded, edges, ctx);
                }

                AddRetryOrJump(ownerName, awaitNode.Otherwise, false, edges, ctx);
                break;
            case RuleNode rule:
                AddRetryOrJump(ownerName, rule.Then, IsRuleBounded(rule), edges, ctx);
                break;
            case DirectiveNode dir:
                AddRetryOrJump(ownerName, dir.Then, dir.Spends is { Count: > 0 }, edges, ctx);
                break;
            case UseNode use:
                edges.Add((use.Target, false));
                break;
        }
    }

    private static void CollectChildJumpEdges(
        IReadOnlyList<BehaviorChild> children,
        string ownerName,
        List<(string Target, bool Bounded)> edges,
        ValidationContext ctx)
    {
        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.InlineNode is not null)
            {
                CollectJumpEdges(c.InlineNode, ownerName, edges, ctx);
            }
            else if (c.RefName is not null)
            {
                edges.Add((c.RefName, false));
            }
        }
    }

    private static void AddRetryOrJump(
        string ownerName,
        NextTarget? target,
        bool bounded,
        List<(string Target, bool Bounded)> edges,
        ValidationContext ctx)
    {
        if (target is not { } t)
        {
            return;
        }

        if (t.Directive == FlowDirective.Retry)
        {
            if (!bounded)
            {
                ctx.Add("AGBT004", ownerName, $"Unbounded retry directive on '{ownerName}' lacks a finite count or positive budget guard.");
            }

            return;
        }

        if (t.IsNodeRef)
        {
            edges.Add((t.TargetNodeName!, bounded));
        }
    }

    private static bool IsRuleBounded(RuleNode rule) =>
        (rule.Spends is { Count: > 0 }) ||
        (GuardExpressionEvaluator.ReferencesBudgetRemaining(rule.Guard) && rule.BudgetCostUsd is > 0m);

    private static bool CanReachUnboundedCycle(
        string origin,
        string current,
        Dictionary<string, List<(string Target, bool Bounded)>> edges,
        HashSet<string> visited,
        bool seenUnboundedOnly)
    {
        if (!edges.TryGetValue(current, out List<(string Target, bool Bounded)>? nexts))
        {
            return false;
        }

        for (int i = 0; i < nexts.Count; i++)
        {
            (string target, bool bounded) = nexts[i];
            if (bounded)
            {
                continue;
            }

            if (string.Equals(target, origin, StringComparison.Ordinal) && seenUnboundedOnly)
            {
                return true;
            }

            if (visited.Add(target) &&
                CanReachUnboundedCycle(origin, target, edges, visited, seenUnboundedOnly))
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckSequenceBackJumps(
        BehaviorNode node,
        string address,
        ValidationContext ctx,
        HashSet<string> visitedRefs)
    {
        if (node is SequenceNode seq)
        {
            CheckSingleSequenceBackJumps(seq, address, ctx);
        }

        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.InlineNode is not null)
            {
                CheckSequenceBackJumps(c.InlineNode, $"{address}/{i}", ctx, visitedRefs);
            }
            else if (c.RefName is not null && visitedRefs.Add(c.RefName) &&
                     ctx.Definition.Nodes.TryGetValue(c.RefName, out BehaviorNode? target))
            {
                CheckSequenceBackJumps(target, c.RefName, ctx, visitedRefs);
            }
        }
    }

    private static void CheckSingleSequenceBackJumps(SequenceNode seq, string address, ValidationContext ctx)
    {
        HashSet<string> earlier = new(StringComparer.Ordinal);
        for (int i = 0; i < seq.Children.Count; i++)
        {
            BehaviorChild c = seq.Children[i];
            if (c.RefName is not null)
            {
                earlier.Add(c.RefName);
            }

            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null)
            {
                continue;
            }

            List<(string Target, bool Bounded)> jumps = [];
            CollectJumpEdges(child, c.RefName ?? $"{address}/{i}", jumps, ctx);
            for (int j = 0; j < jumps.Count; j++)
            {
                if (!jumps[j].Bounded && earlier.Contains(jumps[j].Target))
                {
                    ctx.Add(
                        "AGBT004",
                        c.RefName ?? $"{address}/{i}",
                        $"Unbounded back-jump to earlier sequence step '{jumps[j].Target}' lacks a finite count or positive budget guard.");
                }
            }
        }
    }

    private static void CollectAllGates(
        BehaviorNode node,
        Dictionary<string, int> gateIndices,
        HashSet<string> visitedRefs,
        BehaviorTreeDefinition definition)
    {
        CollectOwnGates(node, gateIndices, visitedRefs, definition);
        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.InlineNode is not null)
            {
                CollectAllGates(c.InlineNode, gateIndices, visitedRefs, definition);
            }
            else if (c.RefName is not null &&
                     visitedRefs.Add(c.RefName) &&
                     definition.Nodes.TryGetValue(c.RefName, out BehaviorNode? target))
            {
                CollectAllGates(target, gateIndices, visitedRefs, definition);
            }
        }
    }

    private static void CollectOwnGates(
        BehaviorNode node,
        Dictionary<string, int> gateIndices,
        HashSet<string> visitedRefs,
        BehaviorTreeDefinition definition)
    {
        switch (node)
        {
            case AgentNode agent:
                AddGateList(gateIndices, agent.RequiresGates);
                break;
            case GateNode gate:
                if (gate.GateName is not null)
                {
                    gateIndices.TryAdd(gate.GateName, gateIndices.Count);
                }

                AddGateList(gateIndices, gate.RequiresGates);
                break;
            case AwaitNode awaitNode:
                AddGateList(gateIndices, awaitNode.RequiresGates);
                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    if (awaitNode.Branches[i].MarkGatePassed is { } m)
                    {
                        gateIndices.TryAdd(m, gateIndices.Count);
                    }
                }

                break;
            case DirectiveNode { MarkGatePassed: { } dm }:
                gateIndices.TryAdd(dm, gateIndices.Count);
                break;
            case RuleNode { MarkGatePassed: { } rm }:
                gateIndices.TryAdd(rm, gateIndices.Count);
                break;
            case UseNode use when visitedRefs.Add(use.Target) &&
                definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target):
                CollectAllGates(target, gateIndices, visitedRefs, definition);
                break;
        }
    }

    private static void AddGateList(Dictionary<string, int> map, IReadOnlyList<string>? names)
    {
        if (names is null)
        {
            return;
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] is { } name)
            {
                map.TryAdd(name, map.Count);
            }
        }
    }

    private static (bool CanSucceed, ulong OutGates) CheckGateDominanceMask(
        BehaviorNode node,
        string address,
        ulong inGates,
        HashSet<string> activeRefs,
        Dictionary<string, int> gateIndices,
        ValidationContext ctx)
    {
        switch (node)
        {
            case AgentNode agent:
                VerifyRequiredGatesMask(agent.RequiresGates, inGates, gateIndices, address, ctx);
                return (true, agent.MutatesWorkspace ? 0UL : inGates);

            case GateNode gate:
                VerifyRequiredGatesMask(gate.RequiresGates, inGates, gateIndices, address, ctx);
                return (true, gate.MarkGateOnPass ? inGates | (1UL << gateIndices[gate.GateName]) : inGates);

            case AwaitNode awaitNode:
                return CheckAwaitDominanceMask(awaitNode, address, inGates, gateIndices, ctx);

            case DirectiveNode dir:
                ulong afterDir = dir.ClearPassedGates ? 0UL : inGates;
                if (dir.MarkGatePassed is not null)
                {
                    afterDir |= 1UL << gateIndices[dir.MarkGatePassed];
                }

                return (true, afterDir);

            case SequenceNode seq:
                return CheckSequenceDominanceMask(seq, address, inGates, activeRefs, gateIndices, ctx);

            case FallbackNode fb:
                return CheckUnionIntersectDominanceMask(fb.Children, address, inGates, activeRefs, skipLeadingReflex: false, gateIndices, ctx);

            case SelectNode sel:
                return CheckUnionIntersectDominanceMask(sel.Children, address, inGates, activeRefs, string.Equals(address, "root", StringComparison.Ordinal), gateIndices, ctx);

            case ParallelNode par:
                return CheckParallelDominanceMask(par, address, inGates, activeRefs, gateIndices, ctx);

            case UseNode use:
                if (!ctx.Definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target) || !activeRefs.Add(use.Target))
                {
                    return (true, inGates);
                }

                (bool ok, ulong outMask) = CheckGateDominanceMask(target, $"{address}~{use.Target}", inGates, activeRefs, gateIndices, ctx);
                activeRefs.Remove(use.Target);
                return (ok, outMask);

            default:
                return (false, inGates);
        }
    }

    private static (bool CanSucceed, ulong OutGates) CheckAwaitDominanceMask(
        AwaitNode awaitNode,
        string address,
        ulong inGates,
        Dictionary<string, int> gateIndices,
        ValidationContext ctx)
    {
        VerifyRequiredGatesMask(awaitNode.RequiresGates, inGates, gateIndices, address, ctx);
        bool hasAny = false;
        ulong intersection = 0UL;
        for (int i = 0; i < awaitNode.Branches.Count; i++)
        {
            RuleNode branch = awaitNode.Branches[i];
            if (branch.Then.IsNodeRef || branch.Then.Directive != FlowDirective.Succeed)
            {
                continue;
            }

            ulong branchOut = branch.ClearPassedGates ? 0UL : inGates;
            if (branch.MarkGatePassed is not null)
            {
                branchOut |= 1UL << gateIndices[branch.MarkGatePassed];
            }

            if (!hasAny)
            {
                hasAny = true;
                intersection = branchOut;
            }
            else
            {
                intersection &= branchOut;
            }
        }

        return hasAny ? (true, intersection) : (true, inGates);
    }

    private static (bool CanSucceed, ulong OutGates) CheckSequenceDominanceMask(
        SequenceNode seq,
        string address,
        ulong inGates,
        HashSet<string> activeRefs,
        Dictionary<string, int> gateIndices,
        ValidationContext ctx)
    {
        ulong current = inGates;
        bool canSucceed = true;
        for (int i = 0; i < seq.Children.Count; i++)
        {
            BehaviorChild c = seq.Children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null)
            {
                continue;
            }

            string childAddr = c.RefName ?? $"{address}/{i}";
            if (c.RefName is not null && !activeRefs.Add(c.RefName))
            {
                continue;
            }

            (bool ok, ulong next) = CheckGateDominanceMask(child, childAddr, current, activeRefs, gateIndices, ctx);
            if (c.RefName is not null)
            {
                activeRefs.Remove(c.RefName);
            }

            canSucceed &= ok;
            current = next;
        }

        return (canSucceed, current);
    }

    private static (bool CanSucceed, ulong OutGates) CheckUnionIntersectDominanceMask(
        IReadOnlyList<BehaviorChild> children,
        string address,
        ulong inGates,
        HashSet<string> activeRefs,
        bool skipLeadingReflex,
        Dictionary<string, int> gateIndices,
        ValidationContext ctx)
    {
        bool hasAny = false;
        ulong intersection = 0UL;
        bool anySucceed = false;
        bool skipping = skipLeadingReflex;

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null || (skipping && (child is RuleNode || IsReflexSelect(child, ctx))))
            {
                continue;
            }

            skipping = false;
            if (c.RefName is not null && !activeRefs.Add(c.RefName))
            {
                continue;
            }

            (bool ok, ulong branchOut) = CheckGateDominanceMask(child, c.RefName ?? $"{address}/{i}", inGates, activeRefs, gateIndices, ctx);
            if (c.RefName is not null)
            {
                activeRefs.Remove(c.RefName);
            }

            if (!ok)
            {
                continue;
            }

            anySucceed = true;
            if (!hasAny)
            {
                hasAny = true;
                intersection = branchOut;
            }
            else
            {
                intersection &= branchOut;
            }
        }

        return (anySucceed, hasAny ? intersection : inGates);
    }

    private static (bool CanSucceed, ulong OutGates) CheckParallelDominanceMask(
        ParallelNode par,
        string address,
        ulong inGates,
        HashSet<string> activeRefs,
        Dictionary<string, int> gateIndices,
        ValidationContext ctx)
    {
        bool anyMutates = false;
        ulong union = inGates;
        HashSet<string> mutateVisited = new(StringComparer.Ordinal);

        for (int i = 0; i < par.Children.Count; i++)
        {
            BehaviorChild c = par.Children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null)
            {
                continue;
            }

            mutateVisited.Clear();
            if (SubtreeMutates(child, ctx, mutateVisited, out _))
            {
                anyMutates = true;
            }

            string childAddr = c.RefName ?? $"{address}/{i}";
            if (c.RefName is not null && !activeRefs.Add(c.RefName))
            {
                continue;
            }

            (_, ulong branchOut) = CheckGateDominanceMask(child, childAddr, inGates, activeRefs, gateIndices, ctx);
            if (c.RefName is not null)
            {
                activeRefs.Remove(c.RefName);
            }

            union |= branchOut;
        }

        return anyMutates ? (true, 0UL) : (true, union);
    }

    private static void VerifyRequiredGatesMask(
        IReadOnlyList<string>? required,
        ulong guaranteed,
        Dictionary<string, int> gateIndices,
        string address,
        ValidationContext ctx)
    {
        if (required is null)
        {
            return;
        }

        for (int i = 0; i < required.Count; i++)
        {
            string gate = required[i];
            if (!gateIndices.TryGetValue(gate, out int idx) || (guaranteed & (1UL << idx)) == 0UL)
            {
                ctx.Add(
                    "AGBT007",
                    address,
                    $"Gate '{gate}' is required at '{address}' but is not guaranteed passed on all incoming paths.");
            }
        }
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckGateDominanceSet(
        BehaviorNode node,
        string address,
        HashSet<string> inGates,
        HashSet<string> activeRefs,
        ValidationContext ctx) => node switch
        {
            AgentNode agent => CheckAgentDominance(agent, address, inGates, ctx),
            GateNode gate => CheckGateNodeDominance(gate, address, inGates, ctx),
            AwaitNode awaitNode => CheckAwaitDominance(awaitNode, address, inGates, ctx),
            DirectiveNode dir => CheckDirectiveDominance(dir, inGates),
            SequenceNode seq => CheckSequenceDominance(seq, address, inGates, activeRefs, ctx),
            FallbackNode fb => CheckUnionIntersectDominance(fb.Children, address, inGates, activeRefs, skipLeadingReflex: false, ctx),
            SelectNode sel => CheckUnionIntersectDominance(sel.Children, address, inGates, activeRefs, string.Equals(address, "root", StringComparison.Ordinal), ctx),
            ParallelNode par => CheckParallelDominance(par, address, inGates, activeRefs, ctx),
            UseNode use => CheckUseDominance(use, address, inGates, activeRefs, ctx),
            _ => (false, new HashSet<string>(inGates, StringComparer.Ordinal)),
        };

    private static (bool CanSucceed, HashSet<string> OutGates) CheckAgentDominance(
        AgentNode agent, string address, HashSet<string> inGates, ValidationContext ctx)
    {
        VerifyRequiredGates(agent.RequiresGates, inGates, address, ctx);
        return (true, agent.MutatesWorkspace
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(inGates, StringComparer.Ordinal));
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckGateNodeDominance(
        GateNode gate, string address, HashSet<string> inGates, ValidationContext ctx)
    {
        VerifyRequiredGates(gate.RequiresGates, inGates, address, ctx);
        HashSet<string> afterGate = new(inGates, StringComparer.Ordinal);
        if (gate.MarkGateOnPass)
        {
            afterGate.Add(gate.GateName);
        }

        return (true, afterGate);
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckDirectiveDominance(
        DirectiveNode dir, HashSet<string> inGates)
    {
        HashSet<string> afterDir = dir.ClearPassedGates
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(inGates, StringComparer.Ordinal);
        if (dir.MarkGatePassed is not null)
        {
            afterDir.Add(dir.MarkGatePassed);
        }

        return (true, afterDir);
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckUseDominance(
        UseNode use, string address, HashSet<string> inGates, HashSet<string> activeRefs, ValidationContext ctx)
    {
        if (!ctx.Definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target) || !activeRefs.Add(use.Target))
        {
            return (true, new HashSet<string>(inGates, StringComparer.Ordinal));
        }

        (bool CanSucceed, HashSet<string> OutGates) res = CheckGateDominanceSet(target, $"{address}~{use.Target}", inGates, activeRefs, ctx);
        activeRefs.Remove(use.Target);
        return res;
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckAwaitDominance(
        AwaitNode awaitNode,
        string address,
        HashSet<string> inGates,
        ValidationContext ctx)
    {
        VerifyRequiredGates(awaitNode.RequiresGates, inGates, address, ctx);
        HashSet<string>? intersection = null;
        for (int i = 0; i < awaitNode.Branches.Count; i++)
        {
            RuleNode branch = awaitNode.Branches[i];
            if (branch.Then.IsNodeRef || branch.Then.Directive != FlowDirective.Succeed)
            {
                continue;
            }

            HashSet<string> branchOut = branch.ClearPassedGates
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(inGates, StringComparer.Ordinal);
            if (branch.MarkGatePassed is not null)
            {
                branchOut.Add(branch.MarkGatePassed);
            }

            if (intersection is null)
            {
                intersection = branchOut;
            }
            else
            {
                intersection.IntersectWith(branchOut);
            }
        }

        return intersection is null
            ? (true, new HashSet<string>(inGates, StringComparer.Ordinal))
            : (true, intersection);
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckSequenceDominance(
        SequenceNode seq,
        string address,
        HashSet<string> inGates,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        HashSet<string> current = new(inGates, StringComparer.Ordinal);
        bool canSucceed = true;
        for (int i = 0; i < seq.Children.Count; i++)
        {
            BehaviorChild c = seq.Children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null)
            {
                continue;
            }

            string childAddr = c.RefName ?? $"{address}/{i}";
            if (c.RefName is not null && !activeRefs.Add(c.RefName))
            {
                continue;
            }

            (bool ok, HashSet<string> next) = CheckGateDominanceSet(child, childAddr, current, activeRefs, ctx);
            if (c.RefName is not null)
            {
                activeRefs.Remove(c.RefName);
            }

            canSucceed &= ok;
            current = next;
        }

        return (canSucceed, current);
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckUnionIntersectDominance(
        IReadOnlyList<BehaviorChild> children,
        string address,
        HashSet<string> inGates,
        HashSet<string> activeRefs,
        bool skipLeadingReflex,
        ValidationContext ctx)
    {
        HashSet<string>? intersection = null;
        bool anySucceed = false;
        bool skipping = skipLeadingReflex;

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null || (skipping && (child is RuleNode || IsReflexSelect(child, ctx))))
            {
                continue;
            }

            skipping = false;
            if (!TryCheckBranchDominance(c, child, $"{address}/{i}", inGates, activeRefs, ctx, out HashSet<string> branchOut))
            {
                continue;
            }

            anySucceed = true;
            if (intersection is null) { intersection = branchOut; }
            else { intersection.IntersectWith(branchOut); }
        }

        return (anySucceed, intersection ?? new HashSet<string>(inGates, StringComparer.Ordinal));
    }

    private static bool TryCheckBranchDominance(
        BehaviorChild childRef,
        BehaviorNode child,
        string fallbackAddr,
        HashSet<string> inGates,
        HashSet<string> activeRefs,
        ValidationContext ctx,
        out HashSet<string> outGates)
    {
        if (childRef.RefName is not null && !activeRefs.Add(childRef.RefName))
        {
            outGates = new HashSet<string>(inGates, StringComparer.Ordinal);
            return false;
        }

        (bool ok, HashSet<string> branchOut) = CheckGateDominanceSet(child, childRef.RefName ?? fallbackAddr, inGates, activeRefs, ctx);
        if (childRef.RefName is not null)
        {
            activeRefs.Remove(childRef.RefName);
        }

        outGates = branchOut;
        return ok;
    }

    private static (bool CanSucceed, HashSet<string> OutGates) CheckParallelDominance(
        ParallelNode par,
        string address,
        HashSet<string> inGates,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        bool anyMutates = false;
        HashSet<string> union = new(inGates, StringComparer.Ordinal);
        HashSet<string> mutateVisited = new(StringComparer.Ordinal);

        for (int i = 0; i < par.Children.Count; i++)
        {
            BehaviorChild c = par.Children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null)
            {
                continue;
            }

            mutateVisited.Clear();
            if (SubtreeMutates(child, ctx, mutateVisited, out _))
            {
                anyMutates = true;
            }

            string childAddr = c.RefName ?? $"{address}/{i}";
            if (c.RefName is not null && !activeRefs.Add(c.RefName))
            {
                continue;
            }

            (_, HashSet<string> branchOut) = CheckGateDominanceSet(child, childAddr, inGates, activeRefs, ctx);
            if (c.RefName is not null)
            {
                activeRefs.Remove(c.RefName);
            }

            union.UnionWith(branchOut);
        }

        return anyMutates
            ? (true, new HashSet<string>(StringComparer.Ordinal))
            : (true, union);
    }

    private static void VerifyRequiredGates(
        IReadOnlyList<string>? required,
        HashSet<string> guaranteed,
        string address,
        ValidationContext ctx)
    {
        if (required is null)
        {
            return;
        }

        for (int i = 0; i < required.Count; i++)
        {
            if (!guaranteed.Contains(required[i]))
            {
                ctx.Add(
                    "AGBT007",
                    address,
                    $"Gate '{required[i]}' is required at '{address}' but is not guaranteed passed on all incoming paths.");
            }
        }
    }

    private static void CheckParallelSafety(ValidationContext ctx)
    {
        CheckParallelInNode(ctx.Definition.Root, "root", ctx, new HashSet<string>(StringComparer.Ordinal));
        foreach (KeyValuePair<string, BehaviorNode> kv in ctx.Definition.Nodes)
        {
            CheckParallelInNode(kv.Value, kv.Key, ctx, new HashSet<string>(StringComparer.Ordinal));
        }
    }

    private static void CheckParallelInNode(
        BehaviorNode node,
        string address,
        ValidationContext ctx,
        HashSet<string> visitedRefs)
    {
        if (node is ParallelNode par)
        {
            ValidateParallelBranchIsolation(par, address, ctx);
        }

        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.InlineNode is not null)
            {
                CheckParallelInNode(c.InlineNode, $"{address}/{i}", ctx, visitedRefs);
            }
            else if (c.RefName is not null && visitedRefs.Add(c.RefName) &&
                     ctx.Definition.Nodes.TryGetValue(c.RefName, out BehaviorNode? target))
            {
                CheckParallelInNode(target, c.RefName, ctx, visitedRefs);
            }
        }
    }

    private static void ValidateParallelBranchIsolation(ParallelNode par, string address, ValidationContext ctx)
    {
        int mutatingCount = 0;
        int gateCount = 0;
        bool allMutatingForked = true;
        HashSet<string> visited = new(StringComparer.Ordinal);

        for (int i = 0; i < par.Children.Count; i++)
        {
            BehaviorNode? child = ResolveChild(par.Children[i], ctx);
            if (child is null)
            {
                continue;
            }

            visited.Clear();
            if (SubtreeMutates(child, ctx, visited, out bool forked))
            {
                mutatingCount++;
                allMutatingForked &= forked;
            }

            visited.Clear();
            if (SubtreeHasGate(child, ctx, visited))
            {
                gateCount++;
            }
        }

        if (mutatingCount > 0 && (mutatingCount > 1 || gateCount > 0) && !allMutatingForked)
        {
            ctx.Add(
                "AGBT008",
                address,
                "ParallelNode mixes a workspace-mutating branch with another mutating or gate-verifying branch without SessionMode=\"fork\".");
        }
    }

    private static bool SubtreeMutates(
        BehaviorNode node,
        ValidationContext ctx,
        HashSet<string> visitedRefs,
        out bool allForked)
    {
        allForked = true;
        if (node is AgentNode agent)
        {
            allForked = string.Equals(agent.SessionMode, "fork", StringComparison.Ordinal);
            return agent.MutatesWorkspace;
        }

        if (node is UseNode use && visitedRefs.Add(use.Target) &&
            ctx.Definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target))
        {
            return SubtreeMutates(target, ctx, visitedRefs, out allForked);
        }

        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return false;
        }

        bool any = false;
        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null)
            {
                continue;
            }

            if (c.RefName is not null && !visitedRefs.Add(c.RefName))
            {
                continue;
            }

            if (SubtreeMutates(child, ctx, visitedRefs, out bool childForked))
            {
                any = true;
                allForked &= childForked;
            }
        }

        return any;
    }

    private static bool SubtreeHasGate(BehaviorNode node, ValidationContext ctx, HashSet<string> visitedRefs)
    {
        if (node is GateNode)
        {
            return true;
        }

        if (node is UseNode use && visitedRefs.Add(use.Target) &&
            ctx.Definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target))
        {
            return SubtreeHasGate(target, ctx, visitedRefs);
        }

        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return false;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            BehaviorNode? child = ResolveChild(c, ctx);
            if (child is null || (c.RefName is not null && !visitedRefs.Add(c.RefName)))
            {
                continue;
            }

            if (SubtreeHasGate(child, ctx, visitedRefs))
            {
                return true;
            }
        }

        return false;
    }

    private static int ComputeMaxTickSteps(BehaviorNode node, HashSet<string> activeRefs, ValidationContext ctx)
    {
        return node switch
        {
            AgentNode or GateNode or AwaitNode => 2,
            RuleNode rule => 1 + (rule.Guard is null ? 0 : Math.Max(1, rule.Guard.Length / 4)),
            DirectiveNode => 2,
            UseNode use when activeRefs.Add(use.Target) &&
                ctx.Definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target) =>
                1 + ComputeAndRelease(target, use.Target, activeRefs, ctx),
            ParallelNode par => 1 + SumChildSteps(par.Children, activeRefs, ctx),
            SequenceNode seq => 1 + MaxChildSteps(seq.Children, activeRefs, ctx),
            FallbackNode fb => 1 + SumChildSteps(fb.Children, activeRefs, ctx),
            SelectNode sel => 1 + SumChildSteps(sel.Children, activeRefs, ctx),
            _ => 1,
        };
    }

    private static int ComputeAndRelease(
        BehaviorNode target,
        string refName,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        int steps = ComputeMaxTickSteps(target, activeRefs, ctx);
        activeRefs.Remove(refName);
        return steps;
    }

    private static int SumChildSteps(
        IReadOnlyList<BehaviorChild> children,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        int total = 0;
        for (int i = 0; i < children.Count; i++)
        {
            total += ChildSteps(children[i], activeRefs, ctx);
        }

        return total;
    }

    private static int MaxChildSteps(
        IReadOnlyList<BehaviorChild> children,
        HashSet<string> activeRefs,
        ValidationContext ctx)
    {
        int max = 0;
        for (int i = 0; i < children.Count; i++)
        {
            int cur = ChildSteps(children[i], activeRefs, ctx);
            if (cur > max)
            {
                max = cur;
            }
        }

        return max;
    }

    private static int ChildSteps(BehaviorChild child, HashSet<string> activeRefs, ValidationContext ctx)
    {
        BehaviorNode? resolved = ResolveChild(child, ctx);
        if (resolved is null)
        {
            return 1;
        }

        if (child.RefName is not null)
        {
            if (!activeRefs.Add(child.RefName))
            {
                return 1;
            }

            return ComputeAndRelease(resolved, child.RefName, activeRefs, ctx);
        }

        return ComputeMaxTickSteps(resolved, activeRefs, ctx);
    }

    private static BehaviorNode? ResolveChild(BehaviorChild child, ValidationContext ctx) =>
        child.InlineNode ?? (child.RefName is not null ? ctx.Definition.Nodes.GetValueOrDefault(child.RefName) : null);

    private static bool IsReflexSelect(BehaviorNode node, ValidationContext ctx)
    {
        if (node is not SelectNode sel || sel.Children.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < sel.Children.Count; i++)
        {
            if (ResolveChild(sel.Children[i], ctx) is not RuleNode)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ValidationContext(BehaviorTreeDefinition definition)
    {
        public BehaviorTreeDefinition Definition { get; } = definition;
        public List<BehaviorProblem> Problems { get; } = [];

        public void Add(string code, string address, string message) =>
            Problems.Add(new BehaviorProblem(code, address, message));
    }
}
