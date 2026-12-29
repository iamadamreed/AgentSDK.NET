using System.Text;

namespace AgentSdk.BehaviorTree.SourceGenerator;

/// <summary>
/// Renders a concise top-to-bottom Unicode tree blueprint for generated XML remarks
/// and <c>Blueprint</c> constants.
/// </summary>
internal static class GeneratorBlueprintRenderer
{
    public static string Render(BehaviorTreeDefinition definition)
    {
        StringBuilder sb = new(512);
        sb.Append("Flow: ");
        sb.Append(definition.Id);
        sb.Append(" v");
        sb.Append(definition.Version);
        sb.Append('\n');

        HashSet<string> visiting = new(StringComparer.Ordinal);
        RenderNode(definition, definition.Root, sb, indent: string.Empty, isLast: true, isRoot: true, visiting);
        return sb.ToString().TrimEnd('\n');
    }

    private static void RenderNode(
        BehaviorTreeDefinition def,
        BehaviorNode node,
        StringBuilder sb,
        string indent,
        bool isLast,
        bool isRoot,
        HashSet<string> visiting)
    {
        string prefix = isRoot ? string.Empty : (isLast ? "└─ " : "├─ ");
        string childIndent = isRoot ? string.Empty : (indent + (isLast ? "   " : "│  "));

        sb.Append(indent);
        sb.Append(prefix);
        sb.Append(FormatNodeHeader(node));
        sb.Append('\n');

        switch (node)
        {
            case SelectNode select:
                RenderChildren(def, select.Children, sb, childIndent, visiting);
                break;

            case FallbackNode fallback:
                RenderChildren(def, fallback.Children, sb, childIndent, visiting);
                break;

            case SequenceNode sequence:
                RenderChildren(def, sequence.Children, sb, childIndent, visiting);
                break;

            case ParallelNode parallel:
                RenderChildren(def, parallel.Children, sb, childIndent, visiting);
                break;

            case AwaitNode awaitNode:
                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    RenderNode(def, awaitNode.Branches[i], sb, childIndent, i == awaitNode.Branches.Count - 1, isRoot: false, visiting);
                }

                break;

            case UseNode use:
                if (def.Nodes.TryGetValue(use.Target, out BehaviorNode? target) && visiting.Add(use.Target))
                {
                    RenderNode(def, target, sb, childIndent, isLast: true, isRoot: false, visiting);
                    visiting.Remove(use.Target);
                }

                break;
        }
    }

    private static void RenderChildren(
        BehaviorTreeDefinition def,
        IReadOnlyList<BehaviorChild> children,
        StringBuilder sb,
        string indent,
        HashSet<string> visiting)
    {
        for (int i = 0; i < children.Count; i++)
        {
            bool last = i == children.Count - 1;
            BehaviorChild child = children[i];
            if (child.IsRef)
            {
                string refName = child.RefName!;
                if (def.Nodes.TryGetValue(refName, out BehaviorNode? refNode) && visiting.Add(refName))
                {
                    sb.Append(indent);
                    sb.Append(last ? "└─ " : "├─ ");
                    sb.Append("▸ ");
                    sb.Append(refName);
                    sb.Append('\n');
                    string nestedIndent = indent + (last ? "   " : "│  ");
                    RenderNode(def, refNode, sb, nestedIndent, isLast: true, isRoot: false, visiting);
                    visiting.Remove(refName);
                }
                else
                {
                    sb.Append(indent);
                    sb.Append(last ? "└─ " : "├─ ");
                    sb.Append("↑ ");
                    sb.Append(refName);
                    sb.Append('\n');
                }
            }
            else if (child.InlineNode is not null)
            {
                RenderNode(def, child.InlineNode, sb, indent, last, isRoot: false, visiting);
            }
        }
    }

    private static string FormatNodeHeader(BehaviorNode node)
    {
        StringBuilder sb = new(96);
        switch (node)
        {
            case SelectNode select:
                sb.Append("▸ Select");
                AppendId(sb, select.Id);
                break;

            case FallbackNode fallback:
                sb.Append("▸ Fallback");
                AppendId(sb, fallback.Id);
                if (fallback.Otherwise.HasValue)
                {
                    sb.Append(" (otherwise: ");
                    sb.Append(fallback.Otherwise.Value.ToTokenString());
                    sb.Append(')');
                }

                break;

            case SequenceNode sequence:
                sb.Append("↓ Sequence");
                AppendId(sb, sequence.Id);
                if (sequence.OnFail.HasValue)
                {
                    sb.Append(" (onFail: ");
                    sb.Append(sequence.OnFail.Value.ToTokenString());
                    sb.Append(')');
                }

                break;

            case ParallelNode parallel:
                sb.Append("▸ Parallel[");
                sb.Append(parallel.Join);
                if (parallel.Join == ParallelJoinMode.Quorum)
                {
                    sb.Append(':');
                    sb.Append(parallel.Quorum);
                }

                sb.Append(']');
                AppendId(sb, parallel.Id);
                break;

            case AgentNode agent:
                sb.Append("▸ Agent:");
                sb.Append(agent.AgentSlug);
                AppendId(sb, agent.Id);
                if (agent.MutatesWorkspace)
                {
                    sb.Append(" [mutates workspace]");
                }

                AppendRequiredGates(sb, agent.RequiresGates);
                AppendPlacement(sb, agent.Placement);
                break;

            case GateNode gate:
                sb.Append("▸ Gate:");
                sb.Append(gate.GateName);
                AppendId(sb, gate.Id);
                AppendRequiredGates(sb, gate.RequiresGates);
                AppendPlacement(sb, gate.Placement);
                break;

            case AwaitNode awaitNode:
                sb.Append("▸ Await");
                if (!string.IsNullOrWhiteSpace(awaitNode.GateName))
                {
                    sb.Append(':');
                    sb.Append(awaitNode.GateName);
                }

                AppendId(sb, awaitNode.Id);
                AppendRequiredGates(sb, awaitNode.RequiresGates);
                break;

            case RuleNode rule:
                sb.Append("▸ When(");
                sb.Append(string.Join("|", rule.When.Values));
                sb.Append(") -> ");
                sb.Append(rule.Then.ToTokenString());
                if (!string.IsNullOrWhiteSpace(rule.Guard))
                {
                    sb.Append(" [guard: ");
                    sb.Append(rule.Guard);
                    sb.Append(']');
                }

                AppendRequiredGates(sb, rule.RequiresGates);
                break;

            case UseNode use:
                sb.Append("↓ Use:");
                sb.Append(use.Target);
                AppendId(sb, use.Id);
                break;

            case DirectiveNode directive:
                sb.Append("▸ Directive -> ");
                sb.Append(directive.Then.ToTokenString());
                AppendId(sb, directive.Id);
                break;

            default:
                sb.Append("▸ ");
                sb.Append(node.GetType().Name);
                break;
        }

        if (node.Counts is { Count: > 0 } counts)
        {
            sb.Append(" {");
            bool first = true;
            foreach (KeyValuePair<string, BehaviorCountSpec> kvp in counts)
            {
                if (!first)
                {
                    sb.Append(", ");
                }

                first = false;
                sb.Append(kvp.Key);
                sb.Append("<=");
                sb.Append(kvp.Value.Cap);
            }

            sb.Append('}');
        }

        return sb.ToString();
    }

    private static void AppendId(StringBuilder sb, string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            sb.Append(" #");
            sb.Append(id);
        }
    }

    private static void AppendRequiredGates(StringBuilder sb, IReadOnlyList<string>? gates)
    {
        if (gates is { Count: > 0 })
        {
            sb.Append(" [requires gates: ");
            sb.Append(string.Join(", ", gates));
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
            sb.Append("worker=");
            sb.Append(workerId);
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
            sb.Append(string.Join(", ", placement.PlacementTags));
            wrote = true;
        }

        if (hasCaps)
        {
            if (wrote)
            {
                sb.Append("; ");
            }

            sb.Append("caps=");
            sb.Append(string.Join(", ", placement.RequiredHostCapabilities));
        }

        sb.Append(']');
    }
}
