namespace AgentSdk.Statechart;

/// <summary>
/// Pure hierarchical statechart geometry helpers: entry leaf resolution, ancestor traversal,
/// LCA computation, history recording, and parallel region completion checks.
/// </summary>
internal static class StatechartHierarchy
{
    public static HashSet<string> ResolveEntryLeaves(
        MachineDefinition definition,
        string stateId,
        IReadOnlyDictionary<string, IReadOnlySet<string>> shallowHistory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> deepHistory)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        ResolveEntryLeavesRecursive(definition, stateId, shallowHistory, deepHistory, result, visiting);
        return result;
    }

    public static bool IsDescendantOrSelf(
        CompiledMachineIndex index,
        string stateId,
        string ancestorId)
    {
        string[] chain = index.GetAncestorChain(stateId);
        for (int i = 0; i < chain.Length; i++)
        {
            if (string.Equals(chain[i], ancestorId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string SummarizeActiveState(
        CompiledMachineIndex index,
        IReadOnlySet<string> activeLeaves)
    {
        if (activeLeaves.Count == 0)
        {
            return string.Empty;
        }

        if (activeLeaves.Count == 1)
        {
            return activeLeaves.First();
        }

        string? commonAncestor = FindDeepestCommonAncestor(index, activeLeaves);
        if (commonAncestor is not null)
        {
            return commonAncestor;
        }

        return string.Join(",", activeLeaves.Order(StringComparer.Ordinal));
    }

    public static bool ComputeIsCompleted(
        MachineDefinition definition,
        HashSet<string> activeLeaves,
        string? parkedFromStateId)
    {
        if (parkedFromStateId is not null || activeLeaves.Count == 0)
        {
            return false;
        }

        foreach (string leafId in activeLeaves)
        {
            if (!definition.States.TryGetValue(leafId, out StateNode? node) ||
                node.Kind != StateNodeKind.Final)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsParallelNodeComplete(
        MachineDefinition definition,
        CompiledMachineIndex index,
        StateNode parallelNode,
        IReadOnlySet<string> activeLeaves)
    {
        bool hasActiveLeaf = false;
        foreach (string leaf in activeLeaves)
        {
            if (IsDescendantOrSelf(index, leaf, parallelNode.Id))
            {
                hasActiveLeaf = true;
                break;
            }
        }

        if (!hasActiveLeaf)
        {
            return false;
        }

        foreach (string childId in parallelNode.ChildIds)
        {
            if (!IsRegionComplete(definition, index, childId, activeLeaves))
            {
                return false;
            }
        }

        return true;
    }

    public static void RecordHistoryForAncestors(
        CompiledMachineIndex index,
        IReadOnlySet<string> exitedLeaves,
        string? stopAtAncestor,
        IReadOnlyDictionary<string, IReadOnlySet<string>> baseShallow,
        IReadOnlyDictionary<string, IReadOnlySet<string>> baseDeep,
        ref Dictionary<string, IReadOnlySet<string>>? mutableShallow,
        ref Dictionary<string, IReadOnlySet<string>>? mutableDeep)
    {
        Dictionary<string, HashSet<string>>? deepByAncestor = null;
        Dictionary<string, HashSet<string>>? shallowByAncestor = null;

        foreach (string leafId in exitedLeaves)
        {
            string[] chain = index.GetAncestorChain(leafId);
            for (int i = 1; i < chain.Length; i++)
            {
                string ancestorId = chain[i];
                if (stopAtAncestor is not null &&
                    string.Equals(ancestorId, stopAtAncestor, StringComparison.Ordinal))
                {
                    break;
                }

                deepByAncestor ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                if (!deepByAncestor.TryGetValue(ancestorId, out HashSet<string>? deepSet))
                {
                    deepSet = new HashSet<string>(StringComparer.Ordinal);
                    deepByAncestor[ancestorId] = deepSet;
                }

                deepSet.Add(leafId);

                shallowByAncestor ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                if (!shallowByAncestor.TryGetValue(ancestorId, out HashSet<string>? shallowSet))
                {
                    shallowSet = new HashSet<string>(StringComparer.Ordinal);
                    shallowByAncestor[ancestorId] = shallowSet;
                }

                shallowSet.Add(chain[i - 1]);
            }
        }

        if (deepByAncestor is not null)
        {
            Dictionary<string, IReadOnlySet<string>> targetDeep = EnsureMutableHistory(baseDeep, ref mutableDeep);
            foreach ((string ancestorId, HashSet<string> deepSet) in deepByAncestor)
            {
                targetDeep[ancestorId] = deepSet;
            }
        }

        if (shallowByAncestor is not null)
        {
            Dictionary<string, IReadOnlySet<string>> targetShallow = EnsureMutableHistory(baseShallow, ref mutableShallow);
            foreach ((string ancestorId, HashSet<string> shallowSet) in shallowByAncestor)
            {
                targetShallow[ancestorId] = shallowSet;
            }
        }
    }

    public static Dictionary<string, IReadOnlySet<string>> EnsureMutableHistory(
        IReadOnlyDictionary<string, IReadOnlySet<string>> original,
        ref Dictionary<string, IReadOnlySet<string>>? mutable)
    {
        if (mutable is not null)
        {
            return mutable;
        }

        mutable = new Dictionary<string, IReadOnlySet<string>>(original.Count, StringComparer.Ordinal);
        foreach ((string key, IReadOnlySet<string> value) in original)
        {
            mutable[key] = value;
        }

        return mutable;
    }

    public static string? FindLowestCommonAncestor(
        MachineDefinition definition,
        CompiledMachineIndex index,
        string sourceStateId,
        string targetStateId)
    {
        if (string.Equals(sourceStateId, targetStateId, StringComparison.Ordinal))
        {
            return definition.States.TryGetValue(sourceStateId, out StateNode? node)
                ? node.ParentId
                : null;
        }

        string[] sourceAncestors = index.GetAncestorChain(sourceStateId);
        string[] targetAncestors = index.GetAncestorChain(targetStateId);
        var targetSet = new HashSet<string>(targetAncestors, StringComparer.Ordinal);

        for (int i = 0; i < sourceAncestors.Length; i++)
        {
            if (targetSet.Contains(sourceAncestors[i]))
            {
                return sourceAncestors[i];
            }
        }

        return null;
    }

    public static string FindExitRoot(
        CompiledMachineIndex index,
        string sourceStateId,
        string? lca)
    {
        if (lca is null)
        {
            string[] chain = index.GetAncestorChain(sourceStateId);
            return chain.Length > 0 ? chain[^1] : sourceStateId;
        }

        if (string.Equals(sourceStateId, lca, StringComparison.Ordinal))
        {
            return sourceStateId;
        }

        return FindDirectChildContaining(index, lca, sourceStateId) ?? sourceStateId;
    }

    public static string? FindDirectChildContaining(
        CompiledMachineIndex index,
        string ancestorId,
        string stateId)
    {
        string[] chain = index.GetAncestorChain(stateId);
        for (int i = 1; i < chain.Length; i++)
        {
            if (string.Equals(chain[i], ancestorId, StringComparison.Ordinal))
            {
                return chain[i - 1];
            }
        }

        return null;
    }

    private static string? FindDeepestCommonAncestor(
        CompiledMachineIndex index,
        IReadOnlySet<string> leafIds)
    {
        List<string>? common = null;
        foreach (string leafId in leafIds)
        {
            string[] chain = index.GetAncestorChain(leafId);
            if (common is null)
            {
                common = [.. chain];
            }
            else
            {
                var set = new HashSet<string>(chain, StringComparer.Ordinal);
                common.RemoveAll(id => !set.Contains(id));
            }
        }

        return common is { Count: > 0 } ? common[0] : null;
    }

    private static bool IsRegionComplete(
        MachineDefinition definition,
        CompiledMachineIndex index,
        string regionId,
        IReadOnlySet<string> activeLeaves)
    {
        if (!definition.States.TryGetValue(regionId, out StateNode? regionNode))
        {
            return false;
        }

        if (regionNode.Kind == StateNodeKind.Final)
        {
            return activeLeaves.Contains(regionNode.Id);
        }

        if (regionNode.Kind == StateNodeKind.Parallel)
        {
            return IsParallelNodeComplete(definition, index, regionNode, activeLeaves);
        }

        if (regionNode.Kind == StateNodeKind.Compound)
        {
            bool anyLeafInRegion = false;
            foreach (string leaf in activeLeaves)
            {
                if (!IsDescendantOrSelf(index, leaf, regionNode.Id))
                {
                    continue;
                }

                anyLeafInRegion = true;
                if (!definition.States.TryGetValue(leaf, out StateNode? leafNode) ||
                    leafNode.Kind != StateNodeKind.Final)
                {
                    return false;
                }
            }

            return anyLeafInRegion;
        }

        return false;
    }

    private static void ResolveEntryLeavesRecursive(
        MachineDefinition definition,
        string stateId,
        IReadOnlyDictionary<string, IReadOnlySet<string>> shallowHistory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> deepHistory,
        HashSet<string> result,
        HashSet<string> visiting)
    {
        if (!visiting.Add(stateId))
        {
            return;
        }

        if (!definition.States.TryGetValue(stateId, out StateNode? node))
        {
            result.Add(stateId);
            visiting.Remove(stateId);
            return;
        }

        switch (node.Kind)
        {
            case StateNodeKind.Atomic:
            case StateNodeKind.Final:
                result.Add(node.Id);
                break;

            case StateNodeKind.Compound:
                string? childId = node.InitialChildId ?? (node.ChildIds.Count > 0 ? node.ChildIds[0] : null);
                if (childId is not null)
                {
                    ResolveEntryLeavesRecursive(definition, childId, shallowHistory, deepHistory, result, visiting);
                }
                else
                {
                    result.Add(node.Id);
                }

                break;

            case StateNodeKind.Parallel:
                if (node.ChildIds.Count == 0)
                {
                    result.Add(node.Id);
                }
                else
                {
                    foreach (string regionId in node.ChildIds)
                    {
                        ResolveEntryLeavesRecursive(definition, regionId, shallowHistory, deepHistory, result, visiting);
                    }
                }

                break;

            case StateNodeKind.ShallowHistory:
                ResolveHistoryNode(definition, node, isDeep: false, shallowHistory, deepHistory, result, visiting);
                break;

            case StateNodeKind.DeepHistory:
                ResolveHistoryNode(definition, node, isDeep: true, shallowHistory, deepHistory, result, visiting);
                break;
        }

        visiting.Remove(stateId);
    }

    private static void ResolveHistoryNode(
        MachineDefinition definition,
        StateNode node,
        bool isDeep,
        IReadOnlyDictionary<string, IReadOnlySet<string>> shallowHistory,
        IReadOnlyDictionary<string, IReadOnlySet<string>> deepHistory,
        HashSet<string> result,
        HashSet<string> visiting)
    {
        IReadOnlyDictionary<string, IReadOnlySet<string>> map = isDeep ? deepHistory : shallowHistory;
        if (node.ParentId is not null &&
            map.TryGetValue(node.ParentId, out IReadOnlySet<string>? targets) &&
            targets.Count > 0)
        {
            // Deep history restores exact saved leaves; shallow history re-enters each saved direct child.
            foreach (string target in targets)
            {
                if (isDeep)
                {
                    result.Add(target);
                }
                else
                {
                    ResolveEntryLeavesRecursive(definition, target, shallowHistory, deepHistory, result, visiting);
                }
            }

            return;
        }

        string? fallback = node.InitialChildId;
        if (fallback is null &&
            node.ParentId is not null &&
            definition.States.TryGetValue(node.ParentId, out StateNode? parentNode))
        {
            fallback = parentNode.InitialChildId;
        }

        if (fallback is not null)
        {
            ResolveEntryLeavesRecursive(definition, fallback, shallowHistory, deepHistory, result, visiting);
        }
        else
        {
            result.Add(node.Id);
        }
    }
}
