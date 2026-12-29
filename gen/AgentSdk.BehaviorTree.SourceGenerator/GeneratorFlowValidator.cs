using System.Globalization;

namespace AgentSdk.BehaviorTree.SourceGenerator;

internal sealed record FlowProblem(string Code, string Message, string Path);

/// <summary>
/// Self-contained <c>netstandard2.0</c> compositional validator checking <c>AGBT001</c>..<c>AGBT010</c>
/// at compile time inside the Roslyn source generator.
/// </summary>
internal static class GeneratorFlowValidator
{
    private const int HardMaxStepsPerTick = 1_000_000;

    private static readonly HashSet<string> s_validSessionModes = new(StringComparer.Ordinal)
    {
        "spawn", "resume", "fork",
    };

    private static readonly HashSet<string> s_knownGuardValueAccessors = new(StringComparer.Ordinal)
    {
        "budget.remaining_usd",
        "event.by_owner",
        "event.by",
        "event.confidence",
        "event.cue",
    };

    private static readonly HashSet<string> s_knownGuardCallAccessors = new(StringComparer.Ordinal)
    {
        "gates.passed",
        "artifacts.exists",
        "counts.spent",
        "ctx.var",
    };

    public static IReadOnlyList<FlowProblem> Validate(BehaviorTreeDefinition definition)
    {
        List<FlowProblem> problems = new();

        // AGBT001: top-level shape
        if (string.IsNullOrWhiteSpace(definition.Id))
        {
            problems.Add(new("AGBT001", "Flow 'id' must be a non-empty string.", "id"));
        }

        if (string.IsNullOrWhiteSpace(definition.Version))
        {
            problems.Add(new("AGBT001", "Flow 'version' must be a non-empty string.", "version"));
        }

        if (definition.Limits.MaxStepsPerTick <= 0)
        {
            problems.Add(new("AGBT001", $"limits.maxStepsPerTick must be greater than 0 (got {definition.Limits.MaxStepsPerTick}).", "limits.maxStepsPerTick"));
        }
        else if (definition.Limits.MaxStepsPerTick > HardMaxStepsPerTick)
        {
            problems.Add(new("AGBT010", $"limits.maxStepsPerTick ({definition.Limits.MaxStepsPerTick}) exceeds the maximum allowed limit of {HardMaxStepsPerTick}.", "limits.maxStepsPerTick"));
        }

        if (definition.Root is RuleNode)
        {
            problems.Add(new("AGBT006", "Root node cannot be a bare rule because it cannot park or produce an outcome on its own.", "root"));
        }

        // Phase 1: Shape (AGBT001), Unknown refs (AGBT002), Undeclared counts (AGBT005),
        //          Silent stalls (AGBT006), Invalid guards (AGBT009), Unbounded loops (AGBT004)
        HashSet<string> emptyCounts = new(StringComparer.Ordinal);
        HashSet<string> visiting = new(StringComparer.Ordinal);
        HashSet<string> ancestorNodeNames = new(StringComparer.Ordinal);
        ValidateStructure(
            definition,
            definition.Root,
            "root",
            isRoot: true,
            inNonSelectComposite: false,
            emptyCounts,
            visiting,
            ancestorNodeNames,
            problems);

        // Phase 2: Synchronous cycles (AGBT003) and named-node reachability
        CheckSyncCycles(definition, problems);

        // Phase 3: Compositional workspace-mutation taint, Fallback gate-intersection (AGBT007),
        //          and parallel mutation race (AGBT008)
        HashSet<string> emptyGates = new(StringComparer.Ordinal);
        HashSet<string> taintVisiting = new(StringComparer.Ordinal);
        _ = EvaluateTaintAndGates(
            definition,
            definition.Root,
            "root",
            isRoot: true,
            emptyGates,
            taintVisiting,
            problems);

        // Phase 4: Worst-case synchronous expansion step bound (AGBT010)
        if (definition.Limits.MaxStepsPerTick > 0 && definition.Limits.MaxStepsPerTick <= HardMaxStepsPerTick)
        {
            int maxSyncSteps = EstimateMaxSyncSteps(definition, definition.Root, new HashSet<string>(StringComparer.Ordinal), 0);
            if (maxSyncSteps > definition.Limits.MaxStepsPerTick)
            {
                problems.Add(new(
                    "AGBT010",
                    $"Static synchronous expansion ({maxSyncSteps} steps) exceeds limits.maxStepsPerTick ({definition.Limits.MaxStepsPerTick}).",
                    "limits.maxStepsPerTick"));
            }
        }

        return problems;
    }

    private static void ValidateStructure(
        BehaviorTreeDefinition def,
        BehaviorNode node,
        string path,
        bool isRoot,
        bool inNonSelectComposite,
        HashSet<string> enclosingCounts,
        HashSet<string> visiting,
        HashSet<string> ancestorNodeNames,
        List<FlowProblem> problems)
    {
        HashSet<string> localCounts = enclosingCounts;
        if (node.Counts is { Count: > 0 } counts)
        {
            localCounts = new HashSet<string>(enclosingCounts, StringComparer.Ordinal);
            foreach (KeyValuePair<string, BehaviorCountSpec> kvp in counts)
            {
                string countPath = $"{path}.counts.{kvp.Key}";
                if (string.IsNullOrWhiteSpace(kvp.Key))
                {
                    problems.Add(new("AGBT001", "Counter name must be non-empty.", countPath));
                    continue;
                }

                if (kvp.Value.Cap <= 0)
                {
                    problems.Add(new("AGBT001", $"Counter '{kvp.Key}' cap must be greater than 0 (got {kvp.Value.Cap}).", countPath));
                }

                CheckTargetExists(def, kvp.Value.Exhausted, $"{countPath}.exhausted", problems);
                localCounts.Add(kvp.Key);
            }
        }

        if (node is RuleNode && inNonSelectComposite)
        {
            problems.Add(new("AGBT006", "Rule nodes are only valid inside a 'select' composite or an 'await' node's branches.", path));
        }

        switch (node)
        {
            case SelectNode select:
                if (select.Children.Count == 0)
                {
                    problems.Add(new("AGBT001", "Select node must have at least one child.", path));
                    return;
                }

                bool hasNonRuleChild = false;
                for (int i = 0; i < select.Children.Count; i++)
                {
                    BehaviorChild child = select.Children[i];
                    if (child.InlineNode is not RuleNode)
                    {
                        hasNonRuleChild = true;
                    }

                    ValidateChild(def, child, $"{path}.children[{i}]", inNonSelectComposite: false, localCounts, visiting, ancestorNodeNames, problems);
                }

                if (isRoot && !hasNonRuleChild)
                {
                    problems.Add(new("AGBT006", "Root select node contains only rules and no executable primary child.", path));
                }

                break;

            case FallbackNode fallback:
                if (fallback.Children.Count == 0)
                {
                    problems.Add(new("AGBT001", "Fallback node must have at least one child.", path));
                    return;
                }

                for (int i = 0; i < fallback.Children.Count; i++)
                {
                    ValidateChild(def, fallback.Children[i], $"{path}.children[{i}]", inNonSelectComposite: true, localCounts, visiting, ancestorNodeNames, problems);
                }

                if (fallback.Otherwise.HasValue)
                {
                    CheckTargetExists(def, fallback.Otherwise.Value, $"{path}.otherwise", problems);
                    CheckBoundedJump(fallback.Otherwise.Value, hasBound: false, ancestorNodeNames, $"{path}.otherwise", problems);
                }

                break;

            case SequenceNode sequence:
                if (sequence.Children.Count == 0)
                {
                    problems.Add(new("AGBT001", "Sequence node must have at least one child.", path));
                    return;
                }

                for (int i = 0; i < sequence.Children.Count; i++)
                {
                    ValidateChild(def, sequence.Children[i], $"{path}.children[{i}]", inNonSelectComposite: true, localCounts, visiting, ancestorNodeNames, problems);
                }

                if (sequence.OnFail.HasValue)
                {
                    CheckTargetExists(def, sequence.OnFail.Value, $"{path}.onFail", problems);
                    CheckBoundedJump(sequence.OnFail.Value, hasBound: false, ancestorNodeNames, $"{path}.onFail", problems);
                }

                break;

            case ParallelNode parallel:
                if (parallel.Children.Count == 0)
                {
                    problems.Add(new("AGBT001", "Parallel node must have at least one child.", path));
                    return;
                }

                if (parallel.Join == ParallelJoinMode.Quorum &&
                    (parallel.Quorum < 1 || parallel.Quorum > parallel.Children.Count))
                {
                    problems.Add(new(
                        "AGBT001",
                        $"Parallel quorum must be between 1 and {parallel.Children.Count} (got {parallel.Quorum}).",
                        $"{path}.quorum"));
                }

                bool hasParallelBound = CheckSpendDeclared(parallel.SpendOnFail, localCounts, $"{path}.spendOnFail", problems);
                if (parallel.OnFail.HasValue)
                {
                    CheckTargetExists(def, parallel.OnFail.Value, $"{path}.onFail", problems);
                    CheckBoundedJump(parallel.OnFail.Value, hasParallelBound, ancestorNodeNames, $"{path}.onFail", problems);
                }

                for (int i = 0; i < parallel.Children.Count; i++)
                {
                    ValidateChild(def, parallel.Children[i], $"{path}.children[{i}]", inNonSelectComposite: true, localCounts, visiting, ancestorNodeNames, problems);
                }

                break;

            case AgentNode agent:
                if (string.IsNullOrWhiteSpace(agent.AgentSlug))
                {
                    problems.Add(new("AGBT001", "Agent node 'agentSlug' must be non-empty.", $"{path}.agentSlug"));
                }

                if (!s_validSessionModes.Contains(agent.SessionMode))
                {
                    problems.Add(new("AGBT001", $"Agent node 'sessionMode' must be 'spawn', 'resume', or 'fork' (got '{agent.SessionMode}').", $"{path}.sessionMode"));
                }

                if (string.IsNullOrWhiteSpace(agent.DoneCue))
                {
                    problems.Add(new("AGBT001", "Agent node 'doneCue' must be non-empty.", $"{path}.doneCue"));
                }

                if (agent.FailCue is not null && string.Equals(agent.DoneCue, agent.FailCue, StringComparison.Ordinal))
                {
                    problems.Add(new("AGBT006", $"Agent node '{agent.AgentSlug}' uses the same cue '{agent.DoneCue}' for both doneCue and failCue.", path));
                }

                ValidateStringListEntries(agent.RequiresGates, $"{path}.requiresGates", problems);
                ValidateStringListEntries(agent.ProducesArtifacts, $"{path}.producesArtifacts", problems);
                ValidatePlacement(agent.Placement, $"{path}.placement", problems);

                bool hasAgentBound = CheckSpendDeclared(agent.SpendOnFail, localCounts, $"{path}.spendOnFail", problems);
                if (agent.OnFail.HasValue)
                {
                    CheckTargetExists(def, agent.OnFail.Value, $"{path}.onFail", problems);
                    CheckBoundedJump(agent.OnFail.Value, hasAgentBound, ancestorNodeNames, $"{path}.onFail", problems);
                }

                break;

            case GateNode gate:
                if (string.IsNullOrWhiteSpace(gate.GateName))
                {
                    problems.Add(new("AGBT001", "Gate node 'gateName' must be non-empty.", $"{path}.gateName"));
                }

                if (string.IsNullOrWhiteSpace(gate.PassCue))
                {
                    problems.Add(new("AGBT001", "Gate node 'passCue' must be non-empty.", $"{path}.passCue"));
                }

                if (string.IsNullOrWhiteSpace(gate.FailCue))
                {
                    problems.Add(new("AGBT001", "Gate node 'failCue' must be non-empty.", $"{path}.failCue"));
                }

                if (string.Equals(gate.PassCue, gate.FailCue, StringComparison.Ordinal))
                {
                    problems.Add(new("AGBT006", $"Gate node '{gate.GateName}' uses the same cue '{gate.PassCue}' for both passCue and failCue.", path));
                }

                ValidateStringListEntries(gate.RequiresGates, $"{path}.requiresGates", problems);
                ValidatePlacement(gate.Placement, $"{path}.placement", problems);

                bool hasGateBound = CheckSpendDeclared(gate.SpendOnFail, localCounts, $"{path}.spendOnFail", problems);
                if (gate.OnFail.HasValue)
                {
                    CheckTargetExists(def, gate.OnFail.Value, $"{path}.onFail", problems);
                    CheckBoundedJump(gate.OnFail.Value, hasGateBound, ancestorNodeNames, $"{path}.onFail", problems);
                }

                break;

            case AwaitNode awaitNode:
                ValidateStringListEntries(awaitNode.RequiresGates, $"{path}.requiresGates", problems);

                if (string.IsNullOrWhiteSpace(awaitNode.GateName) &&
                    awaitNode.Branches.Count == 0 &&
                    !awaitNode.Otherwise.HasValue)
                {
                    problems.Add(new("AGBT006", "Await node has no gateName, no branches, and no otherwise target (silent stall).", path));
                }

                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    ValidateStructure(def, awaitNode.Branches[i], $"{path}.branches[{i}]", isRoot: false, inNonSelectComposite: false, localCounts, visiting, ancestorNodeNames, problems);
                }

                if (awaitNode.Otherwise.HasValue)
                {
                    CheckTargetExists(def, awaitNode.Otherwise.Value, $"{path}.otherwise", problems);
                    CheckBoundedJump(awaitNode.Otherwise.Value, hasBound: false, ancestorNodeNames, $"{path}.otherwise", problems);
                }

                break;

            case RuleNode rule:
                IReadOnlyList<string> cues = rule.When.Values;
                if (cues.Count == 0)
                {
                    problems.Add(new("AGBT001", "Rule node 'when' must contain at least one cue.", $"{path}.when"));
                }
                else
                {
                    for (int i = 0; i < cues.Count; i++)
                    {
                        if (string.IsNullOrWhiteSpace(cues[i]))
                        {
                            problems.Add(new("AGBT001", "Rule cue name must be non-empty.", $"{path}.when[{i}]"));
                        }
                    }
                }

                if (rule.Guard is not null)
                {
                    ValidateGuardExpression(rule.Guard, $"{path}.guard", problems);
                }

                if (rule.BudgetCostUsd.HasValue && rule.BudgetCostUsd.Value < 0m)
                {
                    problems.Add(new("AGBT001", "Rule 'budgetCostUsd' cannot be negative.", $"{path}.budgetCostUsd"));
                }

                if (rule.MarkGatePassed is not null && string.IsNullOrWhiteSpace(rule.MarkGatePassed))
                {
                    problems.Add(new("AGBT001", "Rule 'markGatePassed' must be non-empty when specified.", $"{path}.markGatePassed"));
                }

                ValidateStringListEntries(rule.RequiresGates, $"{path}.requiresGates", problems);
                bool hasRuleSpend = CheckSpendsDeclared(rule.Spends, localCounts, $"{path}.spends", problems);
                bool hasRuleBound = hasRuleSpend || rule.Once == OnceScope.Run || (rule.BudgetCostUsd.HasValue && rule.BudgetCostUsd.Value > 0m);

                CheckTargetExists(def, rule.Then, $"{path}.then", problems);
                CheckBoundedJump(rule.Then, hasRuleBound, ancestorNodeNames, $"{path}.then", problems);
                break;

            case UseNode use:
                if (string.IsNullOrWhiteSpace(use.Target))
                {
                    problems.Add(new("AGBT001", "Use node 'target' must be non-empty.", $"{path}.target"));
                    return;
                }

                if (!def.Nodes.TryGetValue(use.Target, out BehaviorNode? targetNode))
                {
                    problems.Add(new("AGBT002", $"Unknown node reference '{use.Target}'.", $"{path}.target"));
                    return;
                }

                if (!visiting.Add(use.Target))
                {
                    // Cycle reported cleanly in CheckSyncCycles
                    return;
                }

                ancestorNodeNames.Add(use.Target);
                ValidateStructure(def, targetNode, $"nodes.{use.Target}", isRoot: false, inNonSelectComposite, localCounts, visiting, ancestorNodeNames, problems);
                ancestorNodeNames.Remove(use.Target);
                visiting.Remove(use.Target);
                break;

            case DirectiveNode directive:
                if (directive.MarkGatePassed is not null && string.IsNullOrWhiteSpace(directive.MarkGatePassed))
                {
                    problems.Add(new("AGBT001", "Directive 'markGatePassed' must be non-empty when specified.", $"{path}.markGatePassed"));
                }

                bool hasDirBound = CheckSpendsDeclared(directive.Spends, localCounts, $"{path}.spends", problems);
                CheckTargetExists(def, directive.Then, $"{path}.then", problems);
                CheckBoundedJump(directive.Then, hasDirBound, ancestorNodeNames, $"{path}.then", problems);
                break;
        }
    }

    private static void ValidateChild(
        BehaviorTreeDefinition def,
        BehaviorChild child,
        string path,
        bool inNonSelectComposite,
        HashSet<string> localCounts,
        HashSet<string> visiting,
        HashSet<string> ancestorNodeNames,
        List<FlowProblem> problems)
    {
        if (child.IsRef)
        {
            string refName = child.RefName!;
            if (string.IsNullOrWhiteSpace(refName) || !def.Nodes.TryGetValue(refName, out BehaviorNode? refNode))
            {
                problems.Add(new("AGBT002", $"Unknown node reference '{refName}'.", path));
                return;
            }

            if (!visiting.Add(refName))
            {
                return;
            }

            ancestorNodeNames.Add(refName);
            ValidateStructure(def, refNode, $"nodes.{refName}", isRoot: false, inNonSelectComposite, localCounts, visiting, ancestorNodeNames, problems);
            ancestorNodeNames.Remove(refName);
            visiting.Remove(refName);
        }
        else if (child.InlineNode is not null)
        {
            ValidateStructure(def, child.InlineNode, path, isRoot: false, inNonSelectComposite, localCounts, visiting, ancestorNodeNames, problems);
        }
        else
        {
            problems.Add(new("AGBT001", "Child entry must be either a node reference or an inline node.", path));
        }
    }

    private static void ValidateStringListEntries(IReadOnlyList<string>? items, string path, List<FlowProblem> problems)
    {
        if (items is null)
        {
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(items[i]))
            {
                problems.Add(new("AGBT001", $"Entry at {path}[{i}] must be non-empty.", $"{path}[{i}]"));
            }
        }
    }

    private static void ValidatePlacement(NodePlacementSpec? placement, string path, List<FlowProblem> problems)
    {
        if (placement is null)
        {
            return;
        }

        if (placement.TargetWorkerId is not null && !IsValidWorkerId(placement.TargetWorkerId))
        {
            problems.Add(new(
                "AGBT012",
                $"Placement targetWorkerId '{placement.TargetWorkerId}' must be 1..64 ASCII letters, digits, '-' or '_'.",
                $"{path}.targetWorkerId"));
        }

        if (placement.StrictTarget && placement.TargetWorkerId is null)
        {
            problems.Add(new("AGBT012", "Placement 'strictTarget' requires 'targetWorkerId' to be specified.", path));
        }

        for (int i = 0; i < placement.PlacementTags.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(placement.PlacementTags[i]))
            {
                problems.Add(new("AGBT012", $"Placement tag entry at {path}.placementTags[{i}] must be non-empty.", $"{path}.placementTags[{i}]"));
            }
        }

        for (int i = 0; i < placement.RequiredHostCapabilities.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(placement.RequiredHostCapabilities[i]))
            {
                problems.Add(new("AGBT012", $"Required host capability entry at {path}.requiredHostCapabilities[{i}] must be non-empty.", $"{path}.requiredHostCapabilities[{i}]"));
            }
        }
    }

    private static bool IsValidWorkerId(string value)
    {
        if (value.Length is 0 or > 64)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool ok = (c is >= '0' and <= '9')
                || (c is >= 'A' and <= 'Z')
                || (c is >= 'a' and <= 'z')
                || c is '-' or '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static void CheckTargetExists(BehaviorTreeDefinition def, NextTarget target, string path, List<FlowProblem> problems)
    {
        if (target.IsNodeRef && (string.IsNullOrWhiteSpace(target.TargetNodeName) || !def.Nodes.ContainsKey(target.TargetNodeName!)))
        {
            problems.Add(new("AGBT002", $"Unknown target node reference '{target.TargetNodeName}'.", path));
        }
    }

    private static bool CheckSpendDeclared(string? spend, HashSet<string> declared, string path, List<FlowProblem> problems)
    {
        if (spend is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(spend))
        {
            problems.Add(new("AGBT001", "Counter name in 'spendOnFail' must be non-empty.", path));
            return false;
        }

        if (!declared.Contains(spend))
        {
            problems.Add(new("AGBT005", $"Counter '{spend}' is not declared on this node or any enclosing ancestor.", path));
            return false;
        }

        return true;
    }

    private static bool CheckSpendsDeclared(IReadOnlyList<string>? spends, HashSet<string> declared, string path, List<FlowProblem> problems)
    {
        if (spends is null || spends.Count == 0)
        {
            return false;
        }

        bool anyValid = false;
        for (int i = 0; i < spends.Count; i++)
        {
            string name = spends[i];
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add(new("AGBT001", "Counter name in 'spends' must be non-empty.", $"{path}[{i}]"));
                continue;
            }

            if (!declared.Contains(name))
            {
                problems.Add(new("AGBT005", $"Counter '{name}' is not declared on this node or any enclosing ancestor.", $"{path}[{i}]"));
                continue;
            }

            anyValid = true;
        }

        return anyValid;
    }

    private static void CheckBoundedJump(
        NextTarget target,
        bool hasBound,
        HashSet<string> ancestorNodeNames,
        string path,
        List<FlowProblem> problems)
    {
        if (hasBound)
        {
            return;
        }

        if (target.Directive == FlowDirective.Retry)
        {
            problems.Add(new("AGBT004", "Unbounded 'retry' must spend a declared counter, use once='run', or consume budget.", path));
        }
        else if (target.IsNodeRef && target.TargetNodeName is not null && ancestorNodeNames.Contains(target.TargetNodeName))
        {
            problems.Add(new("AGBT004", $"Unbounded back-edge jump to ancestor '{target.TargetNodeName}' must spend a declared counter, use once='run', or consume budget.", path));
        }
    }

    // ---- AGBT003: Synchronous cycle detection ----

    private static void CheckSyncCycles(BehaviorTreeDefinition def, List<FlowProblem> problems)
    {
        HashSet<string> reportedCycles = new(StringComparer.Ordinal);
        HashSet<string> active = new(StringComparer.Ordinal);
        CheckNodeSyncCycles(def, def.Root, active, reportedCycles, problems);

        foreach (KeyValuePair<string, BehaviorNode> kvp in def.Nodes)
        {
            active.Clear();
            active.Add(kvp.Key);
            CheckNodeSyncCycles(def, kvp.Value, active, reportedCycles, problems);
            active.Remove(kvp.Key);
        }
    }

    private static void CheckNodeSyncCycles(
        BehaviorTreeDefinition def,
        BehaviorNode node,
        HashSet<string> active,
        HashSet<string> reportedCycles,
        List<FlowProblem> problems)
    {
        switch (node)
        {
            case SelectNode select:
                foreach (BehaviorChild child in select.Children)
                {
                    CheckChildSyncCycle(def, child, active, reportedCycles, problems);
                }

                break;

            case FallbackNode fallback:
                foreach (BehaviorChild child in fallback.Children)
                {
                    CheckChildSyncCycle(def, child, active, reportedCycles, problems);
                }

                break;

            case SequenceNode sequence:
                foreach (BehaviorChild child in sequence.Children)
                {
                    CheckChildSyncCycle(def, child, active, reportedCycles, problems);
                }

                break;

            case ParallelNode parallel:
                foreach (BehaviorChild child in parallel.Children)
                {
                    CheckChildSyncCycle(def, child, active, reportedCycles, problems);
                }

                break;

            case UseNode use:
                if (def.Nodes.TryGetValue(use.Target, out BehaviorNode? target))
                {
                    if (!active.Add(use.Target))
                    {
                        if (reportedCycles.Add(use.Target))
                        {
                            problems.Add(new("AGBT003", $"Synchronous structural cycle detected involving node '{use.Target}'.", $"nodes.{use.Target}"));
                        }

                        return;
                    }

                    CheckNodeSyncCycles(def, target, active, reportedCycles, problems);
                    active.Remove(use.Target);
                }

                break;

            case DirectiveNode directive:
                if (directive.Then.IsNodeRef && directive.Then.TargetNodeName is not null &&
                    def.Nodes.TryGetValue(directive.Then.TargetNodeName, out BehaviorNode? jumpTarget))
                {
                    if (!active.Add(directive.Then.TargetNodeName))
                    {
                        if (reportedCycles.Add(directive.Then.TargetNodeName))
                        {
                            problems.Add(new("AGBT003", $"Synchronous directive jump cycle detected involving node '{directive.Then.TargetNodeName}'.", $"nodes.{directive.Then.TargetNodeName}"));
                        }

                        return;
                    }

                    CheckNodeSyncCycles(def, jumpTarget, active, reportedCycles, problems);
                    active.Remove(directive.Then.TargetNodeName);
                }

                break;
        }
    }

    private static void CheckChildSyncCycle(
        BehaviorTreeDefinition def,
        BehaviorChild child,
        HashSet<string> active,
        HashSet<string> reportedCycles,
        List<FlowProblem> problems)
    {
        if (child.IsRef && child.RefName is not null && def.Nodes.TryGetValue(child.RefName, out BehaviorNode? target))
        {
            if (!active.Add(child.RefName))
            {
                if (reportedCycles.Add(child.RefName))
                {
                    problems.Add(new("AGBT003", $"Synchronous structural cycle detected involving node '{child.RefName}'.", $"nodes.{child.RefName}"));
                }

                return;
            }

            CheckNodeSyncCycles(def, target, active, reportedCycles, problems);
            active.Remove(child.RefName);
        }
        else if (child.InlineNode is not null)
        {
            CheckNodeSyncCycles(def, child.InlineNode, active, reportedCycles, problems);
        }
    }

    // ---- AGBT007 & AGBT008: Compositional taint & gate intersection ----

    private readonly struct TaintSummary
    {
        public TaintSummary(bool canSucceed, HashSet<string> exitGatesOnSuccess, bool mayMutate, string? firstMutatorPath)
        {
            CanSucceed = canSucceed;
            ExitGatesOnSuccess = exitGatesOnSuccess;
            MayMutate = mayMutate;
            FirstMutatorPath = firstMutatorPath;
        }

        public bool CanSucceed { get; }

        public HashSet<string> ExitGatesOnSuccess { get; }

        public bool MayMutate { get; }

        public string? FirstMutatorPath { get; }
    }

    private static TaintSummary EvaluateTaintAndGates(
        BehaviorTreeDefinition def,
        BehaviorNode node,
        string path,
        bool isRoot,
        HashSet<string> entryGates,
        HashSet<string> visiting,
        List<FlowProblem> problems)
    {
        switch (node)
        {
            case AgentNode agent:
                CheckRequiredGates(agent.RequiresGates, entryGates, path, agent.Id ?? agent.AgentSlug, problems);
                if (agent.MutatesWorkspace)
                {
                    return new TaintSummary(true, EmptySet(), true, agent.Id ?? agent.AgentSlug);
                }

                return new TaintSummary(true, CloneSet(entryGates), false, null);

            case GateNode gate:
                CheckRequiredGates(gate.RequiresGates, entryGates, path, gate.Id ?? gate.GateName, problems);
                HashSet<string> exit = CloneSet(entryGates);
                if (gate.MarkGateOnPass && !string.IsNullOrWhiteSpace(gate.GateName))
                {
                    exit.Add(gate.GateName);
                }

                return new TaintSummary(true, exit, false, null);

            case AwaitNode awaitNode:
                CheckRequiredGates(awaitNode.RequiresGates, entryGates, path, awaitNode.Id ?? awaitNode.GateName ?? "await", problems);
                bool anyMutate = false;
                string? mutPath = null;
                HashSet<string>? intersect = null;
                foreach (RuleNode branch in awaitNode.Branches)
                {
                    if (branch.ClearPassedGates)
                    {
                        anyMutate = true;
                        mutPath ??= branch.Id ?? "rule";
                    }

                    if (branch.Then.Directive == FlowDirective.Succeed)
                    {
                        HashSet<string> branchExit = branch.ClearPassedGates ? EmptySet() : CloneSet(entryGates);
                        if (!string.IsNullOrWhiteSpace(branch.MarkGatePassed))
                        {
                            branchExit.Add(branch.MarkGatePassed!);
                        }

                        intersect = intersect is null ? branchExit : IntersectSets(intersect, branchExit);
                    }
                }

                return new TaintSummary(true, intersect ?? CloneSet(entryGates), anyMutate, mutPath);

            case SequenceNode sequence:
                HashSet<string> current = CloneSet(entryGates);
                bool seqMutates = false;
                string? seqMutPath = null;
                bool seqCanSucceed = true;

                for (int i = 0; i < sequence.Children.Count; i++)
                {
                    TaintSummary childSummary = EvalChild(def, sequence.Children[i], $"{path}.children[{i}]", current, visiting, problems);
                    if (childSummary.MayMutate)
                    {
                        seqMutates = true;
                        seqMutPath ??= childSummary.FirstMutatorPath;
                    }

                    if (!childSummary.CanSucceed)
                    {
                        seqCanSucceed = false;
                        break;
                    }

                    current = childSummary.ExitGatesOnSuccess;
                }

                return new TaintSummary(seqCanSucceed, current, seqMutates, seqMutPath);

            case FallbackNode fallback:
                HashSet<string> nextEntry = CloneSet(entryGates);
                HashSet<string>? fbIntersect = null;
                bool fbMutates = false;
                string? fbMutPath = null;

                for (int i = 0; i < fallback.Children.Count; i++)
                {
                    TaintSummary childSummary = EvalChild(def, fallback.Children[i], $"{path}.children[{i}]", nextEntry, visiting, problems);
                    if (childSummary.MayMutate)
                    {
                        fbMutates = true;
                        fbMutPath ??= childSummary.FirstMutatorPath;
                        nextEntry = EmptySet();
                    }
                    else if (FallbackChildClearsGatesOnFail(def, fallback.Children[i], new HashSet<string>(StringComparer.Ordinal)))
                    {
                        nextEntry = EmptySet();
                    }

                    if (childSummary.CanSucceed)
                    {
                        fbIntersect = fbIntersect is null
                            ? CloneSet(childSummary.ExitGatesOnSuccess)
                            : IntersectSets(fbIntersect, childSummary.ExitGatesOnSuccess);
                    }
                }

                return new TaintSummary(
                    fbIntersect is not null,
                    fbIntersect ?? EmptySet(),
                    fbMutates,
                    fbMutPath);

            case SelectNode select:
                HashSet<string>? selIntersect = null;
                bool selMutates = false;
                string? selMutPath = null;
                bool skippingRootReflexes = isRoot;

                for (int i = 0; i < select.Children.Count; i++)
                {
                    BehaviorChild child = select.Children[i];
                    if (skippingRootReflexes && child.InlineNode is RuleNode)
                    {
                        continue;
                    }

                    skippingRootReflexes = false;
                    TaintSummary childSummary = EvalChild(def, child, $"{path}.children[{i}]", entryGates, visiting, problems);
                    if (childSummary.MayMutate)
                    {
                        selMutates = true;
                        selMutPath ??= childSummary.FirstMutatorPath;
                    }

                    if (childSummary.CanSucceed)
                    {
                        selIntersect = selIntersect is null
                            ? CloneSet(childSummary.ExitGatesOnSuccess)
                            : IntersectSets(selIntersect, childSummary.ExitGatesOnSuccess);
                    }
                }

                return new TaintSummary(
                    selIntersect is not null,
                    selIntersect ?? CloneSet(entryGates),
                    selMutates,
                    selMutPath);

            case ParallelNode parallel:
                List<string> mutators = new();
                HashSet<string> unionGates = CloneSet(entryGates);
                HashSet<string>? interGates = null;

                for (int i = 0; i < parallel.Children.Count; i++)
                {
                    TaintSummary childSummary = EvalChild(def, parallel.Children[i], $"{path}.children[{i}]", entryGates, visiting, problems);
                    if (childSummary.MayMutate)
                    {
                        mutators.Add(childSummary.FirstMutatorPath ?? $"branch[{i}]");
                    }

                    foreach (string g in childSummary.ExitGatesOnSuccess)
                    {
                        unionGates.Add(g);
                    }

                    interGates = interGates is null
                        ? CloneSet(childSummary.ExitGatesOnSuccess)
                        : IntersectSets(interGates, childSummary.ExitGatesOnSuccess);
                }

                if (mutators.Count >= 2)
                {
                    problems.Add(new(
                        "AGBT008",
                        $"Parallel node has multiple workspace-mutating branches ({string.Join(", ", mutators)}), creating a workspace mutation race.",
                        path));
                }

                if (mutators.Count > 0)
                {
                    return new TaintSummary(true, EmptySet(), true, mutators[0]);
                }

                HashSet<string> parExit = parallel.Join == ParallelJoinMode.All
                    ? unionGates
                    : (interGates ?? CloneSet(entryGates));
                return new TaintSummary(true, parExit, false, null);

            case RuleNode rule:
                HashSet<string> ruleExit = rule.ClearPassedGates ? EmptySet() : CloneSet(entryGates);
                if (!string.IsNullOrWhiteSpace(rule.MarkGatePassed))
                {
                    ruleExit.Add(rule.MarkGatePassed!);
                }

                return new TaintSummary(
                    rule.Then.Directive == FlowDirective.Succeed,
                    ruleExit,
                    rule.ClearPassedGates,
                    rule.ClearPassedGates ? (rule.Id ?? "rule") : null);

            case DirectiveNode directive:
                HashSet<string> dirExit = directive.ClearPassedGates ? EmptySet() : CloneSet(entryGates);
                if (!string.IsNullOrWhiteSpace(directive.MarkGatePassed))
                {
                    dirExit.Add(directive.MarkGatePassed!);
                }

                return new TaintSummary(
                    directive.Then.Directive == FlowDirective.Succeed,
                    dirExit,
                    directive.ClearPassedGates,
                    directive.ClearPassedGates ? (directive.Id ?? "directive") : null);

            case UseNode use:
                if (def.Nodes.TryGetValue(use.Target, out BehaviorNode? target) && visiting.Add(use.Target))
                {
                    TaintSummary summary = EvaluateTaintAndGates(def, target, $"nodes.{use.Target}", isRoot: false, entryGates, visiting, problems);
                    visiting.Remove(use.Target);
                    return summary;
                }

                return new TaintSummary(true, CloneSet(entryGates), false, null);

            default:
                return new TaintSummary(true, CloneSet(entryGates), false, null);
        }
    }

    private static TaintSummary EvalChild(
        BehaviorTreeDefinition def,
        BehaviorChild child,
        string path,
        HashSet<string> entryGates,
        HashSet<string> visiting,
        List<FlowProblem> problems)
    {
        if (child.IsRef && child.RefName is not null && def.Nodes.TryGetValue(child.RefName, out BehaviorNode? target))
        {
            if (!visiting.Add(child.RefName))
            {
                return new TaintSummary(true, CloneSet(entryGates), false, null);
            }

            TaintSummary summary = EvaluateTaintAndGates(def, target, $"nodes.{child.RefName}", isRoot: false, entryGates, visiting, problems);
            visiting.Remove(child.RefName);
            return summary;
        }

        if (child.InlineNode is not null)
        {
            return EvaluateTaintAndGates(def, child.InlineNode, path, isRoot: false, entryGates, visiting, problems);
        }

        return new TaintSummary(false, EmptySet(), false, null);
    }

    private static bool FallbackChildClearsGatesOnFail(BehaviorTreeDefinition def, BehaviorChild child, HashSet<string> visiting)
    {
        BehaviorNode? node = null;
        if (child.IsRef && child.RefName is not null && def.Nodes.TryGetValue(child.RefName, out BehaviorNode? refNode))
        {
            if (!visiting.Add(child.RefName))
            {
                return false;
            }

            node = refNode;
        }
        else
        {
            node = child.InlineNode;
        }

        return node switch
        {
            GateNode g => g.ClearGatesOnFail,
            AgentNode a => a.MutatesWorkspace,
            UseNode u when def.Nodes.TryGetValue(u.Target, out BehaviorNode? t) && visiting.Add(u.Target)
                => FallbackChildClearsGatesOnFail(def, BehaviorChild.FromNode(t), visiting),
            _ => false,
        };
    }

    private static void CheckRequiredGates(
        IReadOnlyList<string>? required,
        HashSet<string> guaranteed,
        string path,
        string nodeLabel,
        List<FlowProblem> problems)
    {
        if (required is null)
        {
            return;
        }

        for (int i = 0; i < required.Count; i++)
        {
            string gate = required[i];
            if (string.IsNullOrWhiteSpace(gate))
            {
                continue;
            }

            if (!guaranteed.Contains(gate))
            {
                problems.Add(new(
                    "AGBT007",
                    $"Node '{nodeLabel}' requires gate '{gate}', which is not guaranteed passed on all paths entering it (or was tainted by a workspace-mutating agent).",
                    $"{path}.requiresGates[{i}]"));
            }
        }
    }

    private static HashSet<string> EmptySet() => new(StringComparer.Ordinal);

    private static HashSet<string> CloneSet(HashSet<string> source) => new(source, StringComparer.Ordinal);

    private static HashSet<string> IntersectSets(HashSet<string> a, HashSet<string> b)
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        foreach (string item in a)
        {
            if (b.Contains(item))
            {
                result.Add(item);
            }
        }

        return result;
    }

    // ---- AGBT009: Bounded CEL-shaped guard expression validation ----

    private static void ValidateGuardExpression(string guard, string path, List<FlowProblem> problems)
    {
        if (string.IsNullOrWhiteSpace(guard))
        {
            problems.Add(new("AGBT009", "Guard expression cannot be empty or whitespace.", path));
            return;
        }

        int i = 0;
        int parenDepth = 0;
        int bracketDepth = 0;
        bool expectOperand = true;

        while (i < guard.Length)
        {
            char c = guard[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '(')
            {
                if (!expectOperand)
                {
                    problems.Add(new("AGBT009", $"Unexpected '(' in guard expression '{guard}'.", path));
                    return;
                }

                parenDepth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                if (expectOperand || parenDepth == 0)
                {
                    problems.Add(new("AGBT009", $"Unmatched or misplaced ')' in guard expression '{guard}'.", path));
                    return;
                }

                parenDepth--;
                i++;
                continue;
            }

            if (c == '[')
            {
                bracketDepth++;
                expectOperand = true;
                i++;
                continue;
            }

            if (c == ']')
            {
                if (bracketDepth == 0)
                {
                    problems.Add(new("AGBT009", $"Unmatched ']' in guard expression '{guard}'.", path));
                    return;
                }

                bracketDepth--;
                expectOperand = false;
                i++;
                continue;
            }

            if (c == ',')
            {
                if (bracketDepth == 0 || expectOperand)
                {
                    problems.Add(new("AGBT009", $"Unexpected ',' in guard expression '{guard}'.", path));
                    return;
                }

                expectOperand = true;
                i++;
                continue;
            }

            // String literals ('...' or "...")
            if (c is '"' or '\'')
            {
                if (!expectOperand)
                {
                    problems.Add(new("AGBT009", $"Unexpected string literal in guard expression '{guard}'.", path));
                    return;
                }

                char quote = c;
                i++;
                bool closed = false;
                while (i < guard.Length)
                {
                    if (guard[i] == '\\' && i + 1 < guard.Length)
                    {
                        i += 2;
                        continue;
                    }

                    if (guard[i] == quote)
                    {
                        i++;
                        closed = true;
                        break;
                    }

                    i++;
                }

                if (!closed)
                {
                    problems.Add(new("AGBT009", $"Unterminated string literal in guard expression '{guard}'.", path));
                    return;
                }

                expectOperand = false;
                continue;
            }

            // Numeric literals
            if (char.IsDigit(c))
            {
                if (!expectOperand)
                {
                    problems.Add(new("AGBT009", $"Unexpected number literal in guard expression '{guard}'.", path));
                    return;
                }

                while (i < guard.Length && (char.IsDigit(guard[i]) || guard[i] == '.'))
                {
                    i++;
                }

                expectOperand = false;
                continue;
            }

            // Operators
            if (c is '=' or '!' or '<' or '>' or '&' or '|' or '+' or '-' or '*' or '/' or '%')
            {
                if (c == '!')
                {
                    if (i + 1 < guard.Length && guard[i + 1] == '=')
                    {
                        if (expectOperand)
                        {
                            problems.Add(new("AGBT009", $"Unexpected '!=' operator in guard expression '{guard}'.", path));
                            return;
                        }

                        i += 2;
                        expectOperand = true;
                        continue;
                    }

                    // Unary negation
                    if (!expectOperand)
                    {
                        problems.Add(new("AGBT009", $"Unexpected '!' operator in guard expression '{guard}'.", path));
                        return;
                    }

                    i++;
                    continue;
                }

                if (c == '-' && expectOperand)
                {
                    i++;
                    continue;
                }

                if (c == '=')
                {
                    if (i + 1 >= guard.Length || guard[i + 1] != '=')
                    {
                        problems.Add(new("AGBT009", $"Assignment operator '=' is not permitted in guard expression '{guard}'.", path));
                        return;
                    }

                    if (expectOperand)
                    {
                        problems.Add(new("AGBT009", $"Unexpected '==' operator in guard expression '{guard}'.", path));
                        return;
                    }

                    i += 2;
                    expectOperand = true;
                    continue;
                }

                if (c is '&' or '|')
                {
                    if (i + 1 >= guard.Length || guard[i + 1] != c || expectOperand)
                    {
                        problems.Add(new("AGBT009", $"Invalid logical operator near '{c}' in guard expression '{guard}'.", path));
                        return;
                    }

                    i += 2;
                    expectOperand = true;
                    continue;
                }

                if (expectOperand)
                {
                    problems.Add(new("AGBT009", $"Unexpected operator '{c}' in guard expression '{guard}'.", path));
                    return;
                }

                if (c is '<' or '>' && i + 1 < guard.Length && guard[i + 1] == '=')
                {
                    i += 2;
                }
                else
                {
                    i++;
                }

                expectOperand = true;
                continue;
            }

            // Identifiers (dotted accessors and known call accessors)
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < guard.Length && (char.IsLetterOrDigit(guard[i]) || guard[i] is '_' or '.'))
                {
                    i++;
                }

                string ident = guard.Substring(start, i - start);
                if (string.Equals(ident, "true", StringComparison.Ordinal) ||
                    string.Equals(ident, "false", StringComparison.Ordinal) ||
                    string.Equals(ident, "null", StringComparison.Ordinal))
                {
                    if (!expectOperand)
                    {
                        problems.Add(new("AGBT009", $"Unexpected literal '{ident}' in guard expression '{guard}'.", path));
                        return;
                    }

                    expectOperand = false;
                    continue;
                }

                if (!expectOperand)
                {
                    problems.Add(new("AGBT009", $"Unexpected identifier '{ident}' in guard expression '{guard}'.", path));
                    return;
                }

                // Check for call accessor: name("arg")
                int lookahead = i;
                while (lookahead < guard.Length && char.IsWhiteSpace(guard[lookahead]))
                {
                    lookahead++;
                }

                if (lookahead < guard.Length && guard[lookahead] == '(')
                {
                    if (!s_knownGuardCallAccessors.Contains(ident))
                    {
                        problems.Add(new("AGBT009", $"Unknown guard call accessor '{ident}' in guard expression '{guard}'.", path));
                        return;
                    }

                    i = lookahead + 1;
                    while (i < guard.Length && char.IsWhiteSpace(guard[i]))
                    {
                        i++;
                    }

                    if (i >= guard.Length || (guard[i] != '"' && guard[i] != '\''))
                    {
                        problems.Add(new("AGBT009", $"Guard call accessor '{ident}' requires a string literal argument in '{guard}'.", path));
                        return;
                    }

                    char q = guard[i++];
                    bool closed = false;
                    while (i < guard.Length)
                    {
                        if (guard[i] == '\\' && i + 1 < guard.Length)
                        {
                            i += 2;
                            continue;
                        }

                        if (guard[i] == q)
                        {
                            i++;
                            closed = true;
                            break;
                        }

                        i++;
                    }

                    if (!closed)
                    {
                        problems.Add(new("AGBT009", $"Unterminated string argument in guard call '{ident}' in '{guard}'.", path));
                        return;
                    }

                    while (i < guard.Length && char.IsWhiteSpace(guard[i]))
                    {
                        i++;
                    }

                    if (i >= guard.Length || guard[i] != ')')
                    {
                        problems.Add(new("AGBT009", $"Expected ')' after argument to guard call '{ident}' in '{guard}'.", path));
                        return;
                    }

                    i++;
                    expectOperand = false;
                    continue;
                }

                if (!s_knownGuardValueAccessors.Contains(ident))
                {
                    problems.Add(new("AGBT009", $"Unknown guard identifier '{ident}' in guard expression '{guard}'.", path));
                    return;
                }

                expectOperand = false;
                continue;
            }

            problems.Add(new("AGBT009", $"Unsupported character '{c}' in guard expression '{guard}'.", path));
            return;
        }

        if (parenDepth != 0)
        {
            problems.Add(new("AGBT009", $"Unbalanced parentheses in guard expression '{guard}'.", path));
        }
        else if (bracketDepth != 0)
        {
            problems.Add(new("AGBT009", $"Unbalanced brackets in guard expression '{guard}'.", path));
        }
        else if (expectOperand)
        {
            problems.Add(new("AGBT009", $"Guard expression '{guard}' ends unexpectedly without an operand.", path));
        }
    }

    // ---- AGBT010: Synchronous step bound estimate ----

    private static int EstimateMaxSyncSteps(
        BehaviorTreeDefinition def,
        BehaviorNode node,
        HashSet<string> visiting,
        int depth)
    {
        if (depth > 64)
        {
            return 1;
        }

        switch (node)
        {
            case AgentNode or GateNode or AwaitNode:
                return 1;

            case RuleNode:
                return 1;

            case DirectiveNode:
                return 1;

            case SelectNode select:
                int selSteps = 1;
                foreach (BehaviorChild child in select.Children)
                {
                    selSteps += EstimateChildSteps(def, child, visiting, depth + 1);
                }

                return selSteps;

            case FallbackNode fallback:
                int fbSteps = 1;
                foreach (BehaviorChild child in fallback.Children)
                {
                    fbSteps += EstimateChildSteps(def, child, visiting, depth + 1);
                }

                return fbSteps;

            case SequenceNode sequence:
                int seqSteps = 1;
                foreach (BehaviorChild child in sequence.Children)
                {
                    seqSteps += EstimateChildSteps(def, child, visiting, depth + 1);
                }

                return seqSteps;

            case ParallelNode parallel:
                int parSteps = 1;
                foreach (BehaviorChild child in parallel.Children)
                {
                    parSteps += EstimateChildSteps(def, child, visiting, depth + 1);
                }

                return parSteps;

            case UseNode use:
                if (def.Nodes.TryGetValue(use.Target, out BehaviorNode? target) && visiting.Add(use.Target))
                {
                    int steps = 1 + EstimateMaxSyncSteps(def, target, visiting, depth + 1);
                    visiting.Remove(use.Target);
                    return steps;
                }

                return 1;

            default:
                return 1;
        }
    }

    private static int EstimateChildSteps(
        BehaviorTreeDefinition def,
        BehaviorChild child,
        HashSet<string> visiting,
        int depth)
    {
        if (child.IsRef && child.RefName is not null && def.Nodes.TryGetValue(child.RefName, out BehaviorNode? target))
        {
            if (!visiting.Add(child.RefName))
            {
                return 1;
            }

            int steps = EstimateMaxSyncSteps(def, target, visiting, depth);
            visiting.Remove(child.RefName);
            return steps;
        }

        return child.InlineNode is not null
            ? EstimateMaxSyncSteps(def, child.InlineNode, visiting, depth)
            : 0;
    }
}
