namespace AgentSdk.BehaviorTree;

/// <summary>
/// Helpers for binding canonical agent workspace-mutation capabilities onto a <see cref="BehaviorTreeDefinition"/>
/// without coupling <c>AgentSdk.BehaviorTree</c> to <c>AgentSdk.Capabilities</c>.
/// </summary>
public static class BehaviorTreeCapabilityBinder
{
    /// <summary>
    /// Returns a cloned <see cref="BehaviorTreeDefinition"/> where every <see cref="AgentNode"/> whose slug
    /// reports <see langword="true"/> from <paramref name="doesAgentMutateWorkspace"/> has
    /// <see cref="AgentNode.MutatesWorkspace"/> set to <see langword="true"/>.
    /// </summary>
    /// <param name="definition">Source Behavior Tree definition.</param>
    /// <param name="doesAgentMutateWorkspace">Predicate returning true when the named agent can modify workspace files.</param>
    /// <returns>The updated immutable definition.</returns>
    public static BehaviorTreeDefinition ApplyAgentCapabilities(
        BehaviorTreeDefinition definition,
        Func<string, bool> doesAgentMutateWorkspace)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(doesAgentMutateWorkspace);

        BehaviorNode newRoot = BindNode(definition.Root, doesAgentMutateWorkspace);
        Dictionary<string, BehaviorNode> newNodes = new(definition.Nodes.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, BehaviorNode> kv in definition.Nodes)
        {
            newNodes[kv.Key] = BindNode(kv.Value, doesAgentMutateWorkspace);
        }

        return definition with { Root = newRoot, Nodes = newNodes };
    }

    private static BehaviorNode BindNode(BehaviorNode node, Func<string, bool> mutates) => node switch
    {
        AgentNode agent when !agent.MutatesWorkspace && mutates(agent.AgentSlug) =>
            agent with { MutatesWorkspace = true },
        SelectNode select =>
            select with { Children = BindChildren(select.Children, mutates) },
        FallbackNode fallback =>
            fallback with { Children = BindChildren(fallback.Children, mutates) },
        SequenceNode sequence =>
            sequence with { Children = BindChildren(sequence.Children, mutates) },
        ParallelNode parallel =>
            parallel with { Children = BindChildren(parallel.Children, mutates) },
        _ => node,
    };

    private static BehaviorChild[] BindChildren(
        IReadOnlyList<BehaviorChild> children,
        Func<string, bool> mutates)
    {
        BehaviorChild[] result = new BehaviorChild[children.Count];
        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            result[i] = c.InlineNode is not null
                ? BehaviorChild.FromNode(BindNode(c.InlineNode, mutates))
                : c;
        }

        return result;
    }
}
