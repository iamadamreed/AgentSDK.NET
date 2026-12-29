using System.Text;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Renders a one-way, top-to-bottom Unicode human review blueprint for any
/// <see cref="BehaviorTreeDefinition"/> with expand-once <c>▸</c> shared subtrees,
/// taint/gate annotations, and directional jump arrows (<c>↑</c>/<c>↓</c>).
/// </summary>
public static class BehaviorTreeRenderer
{
    /// <summary>
    /// Renders <paramref name="definition"/> as a readable Unicode tree blueprint.
    /// </summary>
    public static string Render(BehaviorTreeDefinition definition, Func<string, string?>? annotateAddress = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        StringBuilder sb = new();
        sb.Append(definition.Id).Append(" v").Append(definition.Version);
        if (definition.Doc is { Length: > 0 } doc)
        {
            sb.Append(" — ").Append(doc);
        }

        sb.AppendLine();

        Dictionary<string, int> order = BuildNodeOrder(definition);
        HashSet<string> expanded = new(StringComparer.Ordinal);
        RenderNode(sb, definition, definition.Root, "root", string.Empty, true, isRoot: true, order, expanded, annotateAddress);
        return sb.ToString();
    }

    private static Dictionary<string, int> BuildNodeOrder(BehaviorTreeDefinition definition)
    {
        Dictionary<string, int> order = new(StringComparer.Ordinal);
        int counter = 0;
        IndexOrder(definition, definition.Root, order, ref counter, new HashSet<string>(StringComparer.Ordinal));
        return order;
    }

    private static void IndexOrder(
        BehaviorTreeDefinition definition,
        BehaviorNode node,
        Dictionary<string, int> order,
        ref int counter,
        HashSet<string> seen)
    {
        IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
        if (children is null)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.RefName is not null)
            {
                order.TryAdd(c.RefName, counter++);
                if (seen.Add(c.RefName) && definition.Nodes.TryGetValue(c.RefName, out BehaviorNode? target))
                {
                    IndexOrder(definition, target, order, ref counter, seen);
                }
            }
            else if (c.InlineNode is not null)
            {
                IndexOrder(definition, c.InlineNode, order, ref counter, seen);
            }
        }
    }

    private static void RenderNode(
        StringBuilder sb,
        BehaviorTreeDefinition definition,
        BehaviorNode node,
        string address,
        string prefix,
        bool isLast,
        bool isRoot,
        Dictionary<string, int> order,
        HashSet<string> expanded,
        Func<string, string?>? annotate)
    {
        string connector = isRoot ? string.Empty : isLast ? "└─ " : "├─ ";
        sb.Append(prefix).Append(connector);
        AppendNodeLabel(sb, node, address, order);

        if (annotate?.Invoke(address) is { Length: > 0 } note)
        {
            sb.Append("  // ").Append(note);
        }

        sb.AppendLine();

        string childPrefix = isRoot ? string.Empty : prefix + (isLast ? "   " : "│  ");
        RenderCounts(sb, node, childPrefix);
        RenderNodeBody(sb, definition, node, address, childPrefix, order, expanded, annotate);
    }

    private static void RenderNodeBody(
        StringBuilder sb,
        BehaviorTreeDefinition definition,
        BehaviorNode node,
        string address,
        string childPrefix,
        Dictionary<string, int> order,
        HashSet<string> expanded,
        Func<string, string?>? annotate)
    {
        switch (node)
        {
            case SelectNode sel:
                RenderChildren(sb, definition, sel.Children, address, childPrefix, order, expanded, annotate);
                break;
            case FallbackNode fb:
                RenderChildren(sb, definition, fb.Children, address, childPrefix, order, expanded, annotate);
                if (fb.Otherwise is { } fbOtherwise)
                {
                    sb.Append(childPrefix).Append("└─ otherwise ").AppendLine(FormatTargetArrow(fbOtherwise, address, order));
                }

                break;
            case SequenceNode seq:
                RenderChildren(sb, definition, seq.Children, address, childPrefix, order, expanded, annotate);
                if (seq.OnFail is { } seqFail)
                {
                    sb.Append(childPrefix).Append("└─ on fail ").AppendLine(FormatTargetArrow(seqFail, address, order));
                }

                break;
            case ParallelNode par:
                RenderChildren(sb, definition, par.Children, address, childPrefix, order, expanded, annotate);
                if (par.OnFail is { } parFail)
                {
                    sb.Append(childPrefix).Append("└─ on fail ").AppendLine(FormatTargetArrow(parFail, address, order));
                }

                break;
            case AwaitNode awaitNode:
                RenderAwaitBranches(sb, awaitNode, address, childPrefix, order, annotate);
                break;
            case UseNode use:
                RenderUseTarget(sb, definition, use, address, childPrefix, order, expanded, annotate);
                break;
        }
    }

    private static void RenderChildren(
        StringBuilder sb,
        BehaviorTreeDefinition definition,
        IReadOnlyList<BehaviorChild> children,
        string parentAddr,
        string childPrefix,
        Dictionary<string, int> order,
        HashSet<string> expanded,
        Func<string, string?>? annotate)
    {
        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            bool last = i == children.Count - 1;
            if (c.RefName is not null)
            {
                if (!expanded.Add(c.RefName))
                {
                    string connector = last ? "└─ " : "├─ ";
                    sb.Append(childPrefix).Append(connector).Append("▸ ").AppendLine(c.RefName);
                    continue;
                }

                if (definition.Nodes.TryGetValue(c.RefName, out BehaviorNode? target))
                {
                    RenderNode(sb, definition, target, c.RefName, childPrefix, last, isRoot: false, order, expanded, annotate);
                }
                else
                {
                    string connector = last ? "└─ " : "├─ ";
                    sb.Append(childPrefix).Append(connector).Append(c.RefName).AppendLine(" [unresolved]");
                }
            }
            else if (c.InlineNode is not null)
            {
                string addr = c.InlineNode.Id ?? $"{parentAddr}/{i}";
                RenderNode(sb, definition, c.InlineNode, addr, childPrefix, last, isRoot: false, order, expanded, annotate);
            }
        }
    }

    private static void RenderAwaitBranches(
        StringBuilder sb,
        AwaitNode awaitNode,
        string address,
        string childPrefix,
        Dictionary<string, int> order,
        Func<string, string?>? annotate)
    {
        int total = awaitNode.Branches.Count + (awaitNode.Otherwise is not null ? 1 : 0);
        for (int i = 0; i < awaitNode.Branches.Count; i++)
        {
            RuleNode branch = awaitNode.Branches[i];
            bool last = i == total - 1;
            string branchAddr = $"{address}#b{i}";
            sb.Append(childPrefix)
                .Append(last ? "└─ " : "├─ ");
            AppendRuleLabel(sb, branch, address, order);

            if (annotate?.Invoke(branchAddr) is { Length: > 0 } note)
            {
                sb.Append("  // ").Append(note);
            }

            sb.AppendLine();
        }

        if (awaitNode.Otherwise is { } otherwise)
        {
            sb.Append(childPrefix).Append("└─ otherwise ").AppendLine(FormatTargetArrow(otherwise, address, order));
        }
    }

    private static void RenderUseTarget(
        StringBuilder sb,
        BehaviorTreeDefinition definition,
        UseNode use,
        string address,
        string childPrefix,
        Dictionary<string, int> order,
        HashSet<string> expanded,
        Func<string, string?>? annotate)
    {
        if (!expanded.Add(use.Target))
        {
            sb.Append(childPrefix).Append("└─ ▸ ").Append(use.Target).Append(" @ ").AppendLine(address);
            return;
        }

        if (definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target))
        {
            string targetAddr = target.Id is { Length: > 0 } id && !string.Equals(id, use.Target, StringComparison.Ordinal)
                ? $"{use.Target}/{id} @ {address}"
                : $"{use.Target} @ {address}";
            RenderNode(sb, definition, target, targetAddr, childPrefix, true, isRoot: false, order, expanded, annotate);
        }
    }

    private static void RenderCounts(StringBuilder sb, BehaviorNode node, string childPrefix)
    {
        if (node.Counts is null || node.Counts.Count == 0)
        {
            return;
        }

        sb.Append(childPrefix).Append("counts: ");
        int idx = 0;
        foreach (KeyValuePair<string, BehaviorCountSpec> kv in node.Counts)
        {
            if (idx++ > 0)
            {
                sb.Append(", ");
            }

            sb.Append(kv.Key)
                .Append("<=")
                .Append(kv.Value.Cap)
                .Append(" (")
                .Append(kv.Value.Scope)
                .Append(" → ")
                .Append(kv.Value.Exhausted.ToTokenString())
                .Append(')');
        }

        sb.AppendLine();
    }

    private static void AppendNodeLabel(StringBuilder sb, BehaviorNode node, string address, Dictionary<string, int> order)
    {
        switch (node)
        {
            case SelectNode:
                sb.Append("Select (").Append(address).Append(')');
                break;
            case FallbackNode:
                sb.Append("Fallback (").Append(address).Append(')');
                break;
            case SequenceNode:
                sb.Append("Sequence (").Append(address).Append(')');
                break;
            case ParallelNode par:
                if (par.Join == ParallelJoinMode.Quorum)
                {
                    sb.Append("Parallel[Quorum(").Append(par.Quorum).Append(")] (").Append(address).Append(')');
                }
                else
                {
                    sb.Append("Parallel[").Append(par.Join).Append("] (").Append(address).Append(')');
                }

                break;
            case AgentNode agent:
                AppendAgentLabel(sb, agent, address, order);
                break;
            case GateNode gate:
                AppendGateLabel(sb, gate, address, order);
                break;
            case AwaitNode awaitNode:
                AppendAwaitLabel(sb, awaitNode, address);
                break;
            case RuleNode rule:
                AppendRuleLabel(sb, rule, address, order);
                break;
            case UseNode use:
                sb.Append("Use ").Append(use.Target);
                break;
            case DirectiveNode dir:
                sb.Append("Directive → ");
                AppendTargetArrow(sb, dir.Then, address, order);
                break;
            default:
                sb.Append(address);
                break;
        }
    }

    private static void AppendAgentLabel(StringBuilder sb, AgentNode agent, string address, Dictionary<string, int> order)
    {
        sb.Append("Agent ").Append(address).Append(" (").Append(agent.AgentSlug).Append(')');
        if (agent.MutatesWorkspace)
        {
            sb.Append(" [mutates workspace]");
        }

        AppendRequiredGates(sb, agent.RequiresGates);
        AppendPlacement(sb, agent.Placement);
        if (agent.OnFail is { } onFail)
        {
            sb.Append(" | fail ");
            AppendTargetArrow(sb, onFail, address, order);
        }
    }

    private static void AppendGateLabel(StringBuilder sb, GateNode gate, string address, Dictionary<string, int> order)
    {
        sb.Append("Gate ").Append(gate.GateName);
        AppendRequiredGates(sb, gate.RequiresGates);
        AppendPlacement(sb, gate.Placement);
        if (gate.SpendOnFail is not null)
        {
            sb.Append(" [spends: ").Append(gate.SpendOnFail).Append(']');
        }

        if (gate.OnFail is { } onFail)
        {
            sb.Append(" | fail ");
            AppendTargetArrow(sb, onFail, address, order);
        }
    }

    private static void AppendAwaitLabel(StringBuilder sb, AwaitNode awaitNode, string address)
    {
        sb.Append("Await ").Append(address);
        if (awaitNode.GateName is not null)
        {
            sb.Append(" (gate: ").Append(awaitNode.GateName).Append(')');
        }

        AppendRequiredGates(sb, awaitNode.RequiresGates);
    }

    private static void AppendRuleLabel(StringBuilder sb, RuleNode rule, string address, Dictionary<string, int> order)
    {
        sb.Append("when ");
        int cueCount = rule.When.Count;
        for (int i = 0; i < cueCount; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            sb.Append(rule.When.GetAt(i));
        }

        if (rule.Guard is not null)
        {
            sb.Append(" if (").Append(rule.Guard).Append(')');
        }

        if (rule.Spends is { Count: > 0 } spends)
        {
            sb.Append(" [spends: ");
            for (int i = 0; i < spends.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(spends[i]);
            }

            sb.Append(']');
        }

        sb.Append(' ');
        AppendTargetArrow(sb, rule.Then, address, order);
    }

    private static void AppendTargetArrow(StringBuilder sb, NextTarget target, string fromAddress, Dictionary<string, int> order)
    {
        if (!target.IsNodeRef)
        {
            sb.Append("→ ").Append(target.ToTokenString());
            return;
        }

        string name = target.TargetNodeName!;
        if (order.TryGetValue(fromAddress, out int fromIdx) && order.TryGetValue(name, out int toIdx))
        {
            sb.Append(toIdx <= fromIdx ? "↑ " : "↓ ").Append(name);
            return;
        }

        sb.Append("→ ").Append(name);
    }

    private static string FormatTargetArrow(NextTarget target, string fromAddress, Dictionary<string, int> order)
    {
        if (!target.IsNodeRef)
        {
            return $"→ {target.ToTokenString()}";
        }

        string name = target.TargetNodeName!;
        if (order.TryGetValue(fromAddress, out int fromIdx) && order.TryGetValue(name, out int toIdx))
        {
            string arrow = toIdx <= fromIdx ? "↑" : "↓";
            return $"{arrow} {name}";
        }

        return $"→ {name}";
    }

    private static void AppendRequiredGates(StringBuilder sb, IReadOnlyList<string>? gates)
    {
        if (gates is { Count: > 0 })
        {
            sb.Append(" [requires gates: ");
            for (int i = 0; i < gates.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(gates[i]);
            }

            sb.Append(']');
        }
    }

    private static void AppendPlacement(StringBuilder sb, NodePlacementSpec? placement)
    {
        if (placement is null)
        {
            return;
        }

        bool hasWorker = placement.TargetWorkerId is not null;
        bool hasTags = placement.PlacementTags.Count > 0;
        bool hasCaps = placement.RequiredHostCapabilities.Count > 0;
        if (!hasWorker && !hasTags && !hasCaps)
        {
            return;
        }

        sb.Append(" [placement: ");
        bool wrote = false;
        if (placement.TargetWorkerId is { } workerId)
        {
            sb.Append("worker=").Append(workerId);
            if (placement.StrictTarget)
            {
                sb.Append(" (strict)");
            }

            wrote = true;
        }

        if (hasTags)
        {
            if (wrote)
            {
                sb.Append("; ");
            }

            sb.Append("tags=");
            AppendCommaList(sb, placement.PlacementTags);
            wrote = true;
        }

        if (hasCaps)
        {
            if (wrote)
            {
                sb.Append("; ");
            }

            sb.Append("caps=");
            AppendCommaList(sb, placement.RequiredHostCapabilities);
        }

        sb.Append(']');
    }

    private static void AppendCommaList(StringBuilder sb, IReadOnlyList<string> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(items[i]);
        }
    }
}
