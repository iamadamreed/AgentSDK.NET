using System.Globalization;
using System.Text;

namespace AgentSdk.Statechart;

/// <summary>
/// Exports a <see cref="MachineDefinition"/> as a Mermaid <c>stateDiagram-v2</c> diagram.
/// </summary>
public static class MermaidStatechartExporter
{
    /// <summary>
    /// Converts the given statechart definition to Mermaid <c>stateDiagram-v2</c> text.
    /// </summary>
    /// <param name="definition">The statechart definition to export.</param>
    /// <returns>The rendered Mermaid diagram text.</returns>
    public static string Export(MachineDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var sb = new StringBuilder();
        sb.AppendLine("stateDiagram-v2");
        sb.Append("    [*] --> ").AppendLine(definition.InitialStateId);

        foreach (StateNode root in definition.States.Values.OrderBy(static s => s.Id, StringComparer.Ordinal))
        {
            if (root.ParentId is not null)
            {
                continue;
            }

            WriteNodeBlock(definition, root, sb, indentLevel: 1);
        }

        foreach (TransitionDefinition transition in definition.Transitions)
        {
            string label = FormatTransitionLabel(transition);
            sb.Append("    ")
                .Append(transition.SourceStateId)
                .Append(" --> ")
                .Append(transition.TargetStateId)
                .Append(" : ")
                .AppendLine(label);
        }

        foreach (StateNode finalNode in definition.States.Values.OrderBy(static s => s.Id, StringComparer.Ordinal))
        {
            if (finalNode.Kind == StateNodeKind.Final && finalNode.ParentId is null)
            {
                sb.Append("    ")
                    .Append(finalNode.Id)
                    .AppendLine(" --> [*]");
            }
        }

        return sb.ToString();
    }

    private static void WriteNodeBlock(
        MachineDefinition definition,
        StateNode node,
        StringBuilder sb,
        int indentLevel)
    {
        if (node.Kind == StateNodeKind.Compound)
        {
            WriteCompoundBlock(definition, node, sb, indentLevel);
            return;
        }

        if (node.Kind == StateNodeKind.Parallel)
        {
            WriteParallelBlock(definition, node, sb, indentLevel);
            return;
        }

        string indent = new(' ', indentLevel * 4);
        if (!string.IsNullOrEmpty(node.AgentSlug))
        {
            sb.Append(indent).Append(node.Id).Append(" : Agent = ").AppendLine(node.AgentSlug);
        }
        else if (!string.IsNullOrEmpty(node.Description))
        {
            sb.Append(indent).Append(node.Id).Append(" : ").AppendLine(node.Description);
        }

        if (node.Kind == StateNodeKind.Final && node.ParentId is not null)
        {
            sb.Append(indent).Append(node.Id).AppendLine(" --> [*]");
        }
    }

    private static void WriteCompoundBlock(
        MachineDefinition definition,
        StateNode node,
        StringBuilder sb,
        int indentLevel)
    {
        string indent = new(' ', indentLevel * 4);
        string childIndent = new(' ', (indentLevel + 1) * 4);
        sb.Append(indent).Append("state ").Append(node.Id).AppendLine(" {");
        if (node.InitialChildId is not null)
        {
            sb.Append(childIndent).Append("[*] --> ").AppendLine(node.InitialChildId);
        }

        foreach (string childId in node.ChildIds)
        {
            if (definition.States.TryGetValue(childId, out StateNode? child))
            {
                WriteNodeBlock(definition, child, sb, indentLevel + 1);
            }
        }

        sb.Append(indent).AppendLine("}");
    }

    private static void WriteParallelBlock(
        MachineDefinition definition,
        StateNode node,
        StringBuilder sb,
        int indentLevel)
    {
        string indent = new(' ', indentLevel * 4);
        string childIndent = new(' ', (indentLevel + 1) * 4);
        sb.Append(indent).Append("state ").Append(node.Id).AppendLine(" {");
        for (int i = 0; i < node.ChildIds.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(childIndent).AppendLine("--");
            }

            string regionId = node.ChildIds[i];
            if (definition.States.TryGetValue(regionId, out StateNode? region))
            {
                WriteNodeBlock(definition, region, sb, indentLevel + 1);
            }
        }

        sb.Append(indent).AppendLine("}");
    }

    private static string FormatTransitionLabel(TransitionDefinition transition)
    {
        if (transition.Guard is null)
        {
            return transition.EventName;
        }

        var parts = new List<string>();
        TransitionGuardSpec guard = transition.Guard;

        if (guard.MaxRetries is { } maxRetries)
        {
            string key = guard.RetryCounterKey ?? "retries";
            parts.Add($"{key} < {maxRetries.ToString(CultureInfo.InvariantCulture)}");
        }

        if (guard.MinRemainingBudgetUsd is { } minBudget)
        {
            parts.Add($"budget >= {minBudget.ToString("0.00", CultureInfo.InvariantCulture)}");
        }

        foreach (string artifact in guard.RequiredArtifacts)
        {
            parts.Add($"artifact:{artifact}");
        }

        foreach (string gate in guard.RequiredPassedGates)
        {
            parts.Add($"gate:{gate}");
        }

        if (!string.IsNullOrEmpty(guard.CustomGuardName))
        {
            parts.Add(guard.CustomGuardName);
        }

        return parts.Count == 0
            ? transition.EventName
            : $"{transition.EventName} [guard: {string.Join(" & ", parts)}]";
    }
}
