using System.Globalization;
using System.Text;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Exports a <see cref="BehaviorTreeDefinition"/> as a clean Mermaid <c>flowchart TD</c> diagram.
/// </summary>
public static class MermaidBehaviorTreeExporter
{
    /// <summary>
    /// Converts <paramref name="definition"/> into Mermaid flowchart syntax.
    /// </summary>
    public static string Export(BehaviorTreeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        StringBuilder sb = new();
        sb.AppendLine("flowchart TD");
        ExportContext ctx = new(definition, sb);
        string rootId = ctx.EmitNode(definition.Root, "root");
        sb.Append("    %% Flow: ").Append(definition.Id).Append(" v").AppendLine(definition.Version);
        _ = rootId;
        return sb.ToString();
    }

    private sealed class ExportContext(BehaviorTreeDefinition definition, StringBuilder sb)
    {
        private readonly Dictionary<string, string> _namedIds = new(StringComparer.Ordinal);
        private int _nextId;

        public string EmitNode(BehaviorNode node, string displayName)
        {
            string id = $"N{_nextId++.ToString(CultureInfo.InvariantCulture)}";
            string label = EscapeLabel(FormatLabel(node, displayName));
            sb.Append("    ").Append(id).Append("[\"").Append(label).AppendLine("\"]");

            IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
            if (children is not null)
            {
                for (int i = 0; i < children.Count; i++)
                {
                    EmitChildEdge(id, children[i], $"{displayName}/{i}");
                }
            }
            else if (node is AwaitNode awaitNode)
            {
                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    RuleNode branch = awaitNode.Branches[i];
                    string edgeLabel = EscapeLabel(string.Join('|', branch.When.Values));
                    if (branch.Then.IsNodeRef && _namedIds.TryGetValue(branch.Then.TargetNodeName!, out string? targetId))
                    {
                        sb.Append("    ").Append(id).Append(" -. \"").Append(edgeLabel).Append("\" .-> ").AppendLine(targetId);
                    }
                    else
                    {
                        string termId = $"N{_nextId++.ToString(CultureInfo.InvariantCulture)}";
                        sb.Append("    ").Append(termId).Append("(\"").Append(EscapeLabel(branch.Then.ToTokenString())).AppendLine("\")");
                        sb.Append("    ").Append(id).Append(" -- \"").Append(edgeLabel).Append("\" --> ").AppendLine(termId);
                    }
                }
            }
            else if (node is UseNode use && definition.Nodes.TryGetValue(use.Target, out BehaviorNode? target))
            {
                string targetId = EmitNamed(use.Target, target);
                sb.Append("    ").Append(id).Append(" -. \"use\" .-> ").AppendLine(targetId);
            }

            return id;
        }

        private void EmitChildEdge(string parentId, BehaviorChild child, string fallbackName)
        {
            if (child.RefName is not null)
            {
                if (definition.Nodes.TryGetValue(child.RefName, out BehaviorNode? target))
                {
                    string childId = EmitNamed(child.RefName, target);
                    sb.Append("    ").Append(parentId).Append(" --> ").AppendLine(childId);
                }
            }
            else if (child.InlineNode is not null)
            {
                string childId = EmitNode(child.InlineNode, child.InlineNode.Id ?? fallbackName);
                sb.Append("    ").Append(parentId).Append(" --> ").AppendLine(childId);
            }
        }

        private string EmitNamed(string name, BehaviorNode node)
        {
            if (_namedIds.TryGetValue(name, out string? existing))
            {
                return existing;
            }

            string id = $"N{_nextId++.ToString(CultureInfo.InvariantCulture)}";
            _namedIds[name] = id;
            string label = EscapeLabel(FormatLabel(node, name));
            sb.Append("    ").Append(id).Append("[\"").Append(label).AppendLine("\"]");

            IReadOnlyList<BehaviorChild>? children = CompiledBehaviorProgram.GetChildren(node);
            if (children is not null)
            {
                for (int i = 0; i < children.Count; i++)
                {
                    EmitChildEdge(id, children[i], $"{name}/{i}");
                }
            }

            return id;
        }

        private static string FormatLabel(BehaviorNode node, string name) => node switch
        {
            SelectNode => $"Select: {name}",
            FallbackNode => $"Fallback: {name}",
            SequenceNode => $"Sequence: {name}",
            ParallelNode par => $"Parallel[{par.Join}]: {name}",
            AgentNode a => a.MutatesWorkspace ? $"Agent: {name} ({a.AgentSlug}) [mutates]" : $"Agent: {name} ({a.AgentSlug})",
            GateNode g => $"Gate: {g.GateName}",
            AwaitNode => $"Await: {name}",
            RuleNode r => $"Rule: {string.Join('|', r.When.Values)} -> {r.Then.ToTokenString()}",
            UseNode u => $"Use: {u.Target}",
            DirectiveNode d => $"Directive: {d.Then.ToTokenString()}",
            _ => name,
        };

        private static string EscapeLabel(string text) => text.Replace("\"", "'", StringComparison.Ordinal);
    }
}
