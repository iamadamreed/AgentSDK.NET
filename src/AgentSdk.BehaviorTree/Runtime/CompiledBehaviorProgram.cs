using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using CompiledGuard = AgentSdk.BehaviorTree.GuardExpressionEvaluator.CompiledGuard;

namespace AgentSdk.BehaviorTree;

internal sealed class CompiledBehaviorProgram
{
    internal sealed class CompiledScopeNode
    {
        public required BehaviorNode Node { get; init; }
        public required string ScopePath { get; init; }
        public required string DisplayId { get; init; }
        public required string? ParentScopePath { get; init; }
        public required int ChildIndexInParent { get; init; }
        public required string? UseParentScopePath { get; init; }
        public required string[] ChildScopePaths { get; init; }
        public required string[] BranchRuleAddresses { get; init; }
        public required string ChildPrefix { get; init; }
        public required string UsePrefix { get; init; }
        public required string OncePrefix { get; init; }
        public required ActiveLeafCursor CachedCursor { get; init; }
        public required ActiveLeafCursor[] SingleLeafArray { get; init; }
        public required BehaviorEffect[] CachedEnterEffects { get; init; }
        public required string[] CachedDisplayIdArray { get; init; }
        public required CompiledGuard?[] BranchGuards { get; init; }
        public required CompiledGuard? RuleGuard { get; init; }
    }
    private static readonly ConditionalWeakTable<BehaviorTreeDefinition, CompiledBehaviorProgram> Cache = new();

    public static readonly string[] SmallIntStrings = CreateSmallIntStrings(64);

    public BehaviorTreeDefinition Definition { get; }
    public string FlowHash { get; }
    public FrozenDictionary<string, BehaviorNode> NamedNodes { get; }
    public FrozenDictionary<string, BehaviorCountSpec> DeclaredCounts { get; }
    public FrozenDictionary<string, IReadOnlyList<CompiledNodeSite>> NamedNodeSites { get; }
    public FrozenDictionary<string, string> ScopeDisplayIds { get; }
    public FrozenDictionary<string, CompiledScopeNode> ScopeNodes { get; }
    public FrozenDictionary<string, CompiledGuard> CompiledGuards { get; }
    public CompiledScopeNode RootScope { get; }

    private CompiledBehaviorProgram(BehaviorTreeDefinition definition)
    {
        Definition = definition;
        FlowHash = definition.ComputeHash();
        NamedNodes = definition.Nodes.ToFrozenDictionary(StringComparer.Ordinal);

        Dictionary<string, BehaviorCountSpec> counts = new(StringComparer.Ordinal);
        Dictionary<string, List<CompiledNodeSite>> sites = new(StringComparer.Ordinal);
        Dictionary<string, string> displayIds = new(StringComparer.Ordinal);
        Dictionary<string, CompiledScopeNode> scopeNodes = new(StringComparer.Ordinal);
        Dictionary<string, CompiledGuard> guards = new(StringComparer.Ordinal);
        HashSet<string> visitedRefs = new(StringComparer.Ordinal);

        IndexNode(definition.Root, "root", definition.Root.Id ?? "root", parentScope: null, childIndex: -1, useParentScope: null, counts, sites, displayIds, scopeNodes, guards, visitedRefs);

        HashSet<string> collectSeen = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, BehaviorNode> kv in definition.Nodes)
        {
            collectSeen.Clear();
            CollectCountsAndGuards(kv.Value, counts, guards, collectSeen);
        }

        DeclaredCounts = counts.ToFrozenDictionary(StringComparer.Ordinal);
        NamedNodeSites = sites.ToFrozenDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<CompiledNodeSite>)kv.Value,
            StringComparer.Ordinal);
        ScopeDisplayIds = displayIds.ToFrozenDictionary(StringComparer.Ordinal);
        ScopeNodes = scopeNodes.ToFrozenDictionary(StringComparer.Ordinal);
        CompiledGuards = guards.ToFrozenDictionary(StringComparer.Ordinal);
        RootScope = ScopeNodes["root"];
    }

    public static CompiledBehaviorProgram GetOrCompile(BehaviorTreeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return Cache.GetValue(definition, static d => new CompiledBehaviorProgram(d));
    }

    public static string FormatSmallInt(int value) =>
        (uint)value < (uint)SmallIntStrings.Length
            ? SmallIntStrings[value]
            : value.ToString(CultureInfo.InvariantCulture);

    public BehaviorNode? ResolveChild(BehaviorChild child) =>
        child.InlineNode is not null
            ? child.InlineNode
            : child.RefName is not null && NamedNodes.TryGetValue(child.RefName, out BehaviorNode? target)
                ? target
                : null;

    public bool TryGetScopeNode(string scopePath, out CompiledScopeNode? scopeNode) =>
        ScopeNodes.TryGetValue(scopePath, out scopeNode);

    public BehaviorNode? ResolveNodeAtScope(string scopePath)
    {
        if (ScopeNodes.TryGetValue(scopePath, out CompiledScopeNode? known))
        {
            return known.Node;
        }

        if (string.Equals(scopePath, "root", StringComparison.Ordinal))
        {
            return Definition.Root;
        }

        ReadOnlySpan<char> span = scopePath.AsSpan();
        if (span.StartsWith('@'))
        {
            ReadOnlySpan<char> rest = span[1..];
            int sep = FindFirstSeparator(rest);
            ReadOnlySpan<char> rootName = sep < 0 ? rest : rest[..sep];
            if (!NamedNodes.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(rootName, out BehaviorNode? start))
            {
                return null;
            }

            return sep < 0 ? start : WalkSuffix(start, rest[sep..]);
        }

        if (span.StartsWith("root", StringComparison.Ordinal))
        {
            return WalkSuffix(Definition.Root, span[4..]);
        }

        return null;
    }

    public string ResolveDisplayId(string scopePath, BehaviorNode? node = null)
    {
        if (ScopeNodes.TryGetValue(scopePath, out CompiledScopeNode? known))
        {
            return known.DisplayId;
        }

        if (ScopeDisplayIds.TryGetValue(scopePath, out string? knownId))
        {
            return knownId;
        }

        if (node?.Id is { Length: > 0 } nodeId)
        {
            return nodeId;
        }

        if (scopePath.StartsWith('@'))
        {
            return scopePath[1..];
        }

        return scopePath;
    }

    public string FindBestJumpScopePath(string fromScopePath, string targetName)
    {
        if (!NamedNodeSites.TryGetValue(targetName, out IReadOnlyList<CompiledNodeSite>? candidates) ||
            candidates.Count == 0)
        {
            return $"@{targetName}";
        }

        if (candidates.Count == 1)
        {
            return candidates[0].ScopePath;
        }

        CompiledNodeSite best = candidates[0];
        int bestPrefix = CommonPrefixLength(fromScopePath.AsSpan(), best.ScopePath.AsSpan());
        for (int i = 1; i < candidates.Count; i++)
        {
            int len = CommonPrefixLength(fromScopePath.AsSpan(), candidates[i].ScopePath.AsSpan());
            if (len > bestPrefix)
            {
                bestPrefix = len;
                best = candidates[i];
            }
        }

        return best.ScopePath;
    }

    public static bool TrySplitParentScope(ReadOnlySpan<char> scopePath, out ReadOnlySpan<char> parentPath, out int childIndex)
    {
        childIndex = -1;
        parentPath = default;

        int lastSlash = scopePath.LastIndexOf('/');
        int lastTilde = scopePath.LastIndexOf('~');
        if (lastSlash < 0 || lastTilde > lastSlash)
        {
            return false;
        }

        ReadOnlySpan<char> indexPart = scopePath[(lastSlash + 1)..];
        if (!int.TryParse(indexPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out childIndex))
        {
            return false;
        }

        parentPath = scopePath[..lastSlash];
        return true;
    }

    public static bool TrySplitParentScope(string scopePath, out string parentPath, out int childIndex)
    {
        if (!TrySplitParentScope(scopePath.AsSpan(), out ReadOnlySpan<char> parentSpan, out childIndex))
        {
            parentPath = string.Empty;
            return false;
        }

        parentPath = parentSpan.ToString();
        return true;
    }

    public static bool TryStripUseSuffix(ReadOnlySpan<char> scopePath, out ReadOnlySpan<char> useNodeScopePath)
    {
        int lastTilde = scopePath.LastIndexOf('~');
        int lastSlash = scopePath.LastIndexOf('/');
        if (lastTilde >= 0 && lastTilde > lastSlash)
        {
            useNodeScopePath = scopePath[..lastTilde];
            return true;
        }

        useNodeScopePath = default;
        return false;
    }

    public static bool TryStripUseSuffix(string scopePath, out string useNodeScopePath)
    {
        if (!TryStripUseSuffix(scopePath.AsSpan(), out ReadOnlySpan<char> useSpan))
        {
            useNodeScopePath = string.Empty;
            return false;
        }

        useNodeScopePath = useSpan.ToString();
        return true;
    }

    private BehaviorNode? WalkSuffix(BehaviorNode current, ReadOnlySpan<char> suffix)
    {
        FrozenDictionary<string, BehaviorNode>.AlternateLookup<ReadOnlySpan<char>> namedLookup =
            NamedNodes.GetAlternateLookup<ReadOnlySpan<char>>();

        int i = 0;
        while (i < suffix.Length)
        {
            char sep = suffix[i++];
            int start = i;
            while (i < suffix.Length && suffix[i] is not ('/' or '~'))
            {
                i++;
            }

            ReadOnlySpan<char> token = suffix[start..i];
            if (sep == '~')
            {
                if (!namedLookup.TryGetValue(token, out BehaviorNode? nextNamed))
                {
                    return null;
                }

                current = nextNamed;
            }
            else if (sep == '/')
            {
                if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                {
                    return null;
                }

                IReadOnlyList<BehaviorChild>? children = GetChildren(current);
                if (children is null || idx < 0 || idx >= children.Count)
                {
                    return null;
                }

                BehaviorNode? next = ResolveChild(children[idx]);
                if (next is null)
                {
                    return null;
                }

                current = next;
            }
        }

        return current;
    }

    private static CompiledGuard? CompileGuardIfPresent(string? guard, Dictionary<string, CompiledGuard> guards)
    {
        if (guard is null)
        {
            return null;
        }

        if (guards.TryGetValue(guard, out CompiledGuard? existing))
        {
            return existing;
        }

        if (GuardExpressionEvaluator.TryCompile(guard, out CompiledGuard? compiled, out _) && compiled is not null)
        {
            guards[guard] = compiled;
            return compiled;
        }

        return null;
    }

    private void IndexNode(
        BehaviorNode node,
        string scopePath,
        string displayId,
        string? parentScope,
        int childIndex,
        string? useParentScope,
        Dictionary<string, BehaviorCountSpec> counts,
        Dictionary<string, List<CompiledNodeSite>> sites,
        Dictionary<string, string> displayIds,
        Dictionary<string, CompiledScopeNode> scopeNodes,
        Dictionary<string, CompiledGuard> guards,
        HashSet<string> activeRefs)
    {
        displayIds[scopePath] = displayId;
        if (node.Counts is not null)
        {
            foreach (KeyValuePair<string, BehaviorCountSpec> kv in node.Counts)
            {
                counts.TryAdd(kv.Key, kv.Value);
            }
        }

        IReadOnlyList<BehaviorChild>? children = GetChildren(node);
        string[] childScopePaths = children is { Count: > 0 }
            ? new string[children.Count]
            : node is UseNode useRef
                ? [$"{scopePath}~{useRef.Target}"]
                : [];

        (string[] branchRuleAddresses, CompiledGuard?[] branchGuards, CompiledGuard? ruleGuard) =
            BuildGuardMetadata(node, scopePath, guards);

        if (children is not null)
        {
            for (int i = 0; i < children.Count; i++)
            {
                string childPath = $"{scopePath}/{FormatSmallInt(i)}";
                childScopePaths[i] = childPath;
                IndexChild(children[i], childPath, scopePath, i, counts, sites, displayIds, scopeNodes, guards, activeRefs);
            }
        }
        else if (node is UseNode use &&
                 NamedNodes.TryGetValue(use.Target, out BehaviorNode? target) &&
                 activeRefs.Add(use.Target))
        {
            IndexNode(target, childScopePaths[0], $"{use.Target} @ {displayId}", parentScope: null, childIndex: -1, useParentScope: scopePath, counts, sites, displayIds, scopeNodes, guards, activeRefs);
            activeRefs.Remove(use.Target);
        }

        ActiveLeafCursor cursor = CreateLeafCursor(node, displayId, scopePath);
        scopeNodes[scopePath] = new CompiledScopeNode
        {
            Node = node,
            ScopePath = scopePath,
            DisplayId = displayId,
            ParentScopePath = parentScope,
            ChildIndexInParent = childIndex,
            UseParentScopePath = useParentScope,
            ChildScopePaths = childScopePaths,
            BranchRuleAddresses = branchRuleAddresses,
            ChildPrefix = $"{scopePath}/",
            UsePrefix = $"{scopePath}~",
            OncePrefix = $"{scopePath}#",
            CachedCursor = cursor,
            SingleLeafArray = node is AgentNode or GateNode or AwaitNode ? [cursor] : [],
            CachedEnterEffects = CreateEnterEffects(node, displayId),
            CachedDisplayIdArray = [displayId],
            BranchGuards = branchGuards,
            RuleGuard = ruleGuard,
        };
    }

    private static (string[] BranchRuleAddresses, CompiledGuard?[] BranchGuards, CompiledGuard? RuleGuard)
        BuildGuardMetadata(BehaviorNode node, string scopePath, Dictionary<string, CompiledGuard> guards)
    {
        if (node is AwaitNode awaitNode && awaitNode.Branches.Count > 0)
        {
            string[] addresses = new string[awaitNode.Branches.Count];
            CompiledGuard?[] branchGuards = new CompiledGuard?[awaitNode.Branches.Count];
            for (int i = 0; i < awaitNode.Branches.Count; i++)
            {
                addresses[i] = $"{scopePath}#b{FormatSmallInt(i)}";
                branchGuards[i] = CompileGuardIfPresent(awaitNode.Branches[i].Guard, guards);
            }

            return (addresses, branchGuards, null);
        }

        return ([], [], node is RuleNode ruleNode ? CompileGuardIfPresent(ruleNode.Guard, guards) : null);
    }

    private static ActiveLeafCursor CreateLeafCursor(BehaviorNode node, string displayId, string scopePath) => node switch
    {
        AgentNode agent => new ActiveLeafCursor(displayId, scopePath, IsAgentLeaf: true, MutatesWorkspace: agent.MutatesWorkspace),
        GateNode => new ActiveLeafCursor(displayId, scopePath, IsAgentLeaf: false, MutatesWorkspace: false),
        AwaitNode => new ActiveLeafCursor(displayId, scopePath, IsAgentLeaf: false, MutatesWorkspace: false),
        _ => default,
    };

    private static BehaviorEffect[] CreateEnterEffects(BehaviorNode node, string displayId) => node switch
    {
        AgentNode agent => [new SpawnAgentEffect(agent.AgentSlug, displayId, agent.PromptTemplate, agent.SessionMode, agent.Placement)],
        GateNode gate => [new EvaluateGateEffect(gate.GateName, displayId, gate.Placement)],
        AwaitNode aw when aw.GateName is not null => [new EvaluateGateEffect(aw.GateName, displayId)],
        AwaitNode aw => [new ParkForHumanEffect(aw.Reason ?? "Awaiting input.", displayId)],
        _ => [],
    };

    private void IndexChild(
        BehaviorChild child,
        string childPath,
        string parentScope,
        int childIndex,
        Dictionary<string, BehaviorCountSpec> counts,
        Dictionary<string, List<CompiledNodeSite>> sites,
        Dictionary<string, string> displayIds,
        Dictionary<string, CompiledScopeNode> scopeNodes,
        Dictionary<string, CompiledGuard> guards,
        HashSet<string> activeRefs)
    {
        BehaviorNode? resolved = ResolveChild(child);
        if (resolved is null)
        {
            return;
        }

        string display = child.RefName ?? resolved.Id ?? childPath;
        if (child.RefName is not null)
        {
            if (!sites.TryGetValue(child.RefName, out List<CompiledNodeSite>? list))
            {
                list = [];
                sites[child.RefName] = list;
            }

            list.Add(new CompiledNodeSite(childPath, display));
            if (!activeRefs.Add(child.RefName))
            {
                return;
            }

            IndexNode(resolved, childPath, display, parentScope, childIndex, useParentScope: null, counts, sites, displayIds, scopeNodes, guards, activeRefs);
            activeRefs.Remove(child.RefName);
            return;
        }

        IndexNode(resolved, childPath, display, parentScope, childIndex, useParentScope: null, counts, sites, displayIds, scopeNodes, guards, activeRefs);
    }

    private void CollectCountsAndGuards(
        BehaviorNode node,
        Dictionary<string, BehaviorCountSpec> counts,
        Dictionary<string, CompiledGuard> guards,
        HashSet<string> seen)
    {
        if (node.Counts is not null)
        {
            foreach (KeyValuePair<string, BehaviorCountSpec> kv in node.Counts)
            {
                counts.TryAdd(kv.Key, kv.Value);
            }
        }

        if (node is RuleNode rule)
        {
            _ = CompileGuardIfPresent(rule.Guard, guards);
        }
        else if (node is AwaitNode aw)
        {
            for (int i = 0; i < aw.Branches.Count; i++)
            {
                _ = CompileGuardIfPresent(aw.Branches[i].Guard, guards);
            }
        }

        IReadOnlyList<BehaviorChild>? children = GetChildren(node);
        if (children is null)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            BehaviorChild c = children[i];
            if (c.RefName is not null && !seen.Add(c.RefName))
            {
                continue;
            }

            BehaviorNode? next = ResolveChild(c);
            if (next is not null)
            {
                CollectCountsAndGuards(next, counts, guards, seen);
            }
        }
    }

    internal static IReadOnlyList<BehaviorChild>? GetChildren(BehaviorNode node) => node switch
    {
        SelectNode s => s.Children,
        FallbackNode f => f.Children,
        SequenceNode q => q.Children,
        ParallelNode p => p.Children,
        _ => null,
    };

    private static int FindFirstSeparator(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] is '/' or '~')
            {
                return i;
            }
        }

        return -1;
    }

    private static int CommonPrefixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int max = Math.Min(a.Length, b.Length);
        int lastSep = 0;
        for (int i = 0; i < max; i++)
        {
            if (a[i] != b[i])
            {
                return lastSep;
            }

            if (a[i] is '/' or '~')
            {
                lastSep = i + 1;
            }
        }

        return lastSep;
    }

    private static string[] CreateSmallIntStrings(int count)
    {
        string[] values = new string[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = i.ToString(CultureInfo.InvariantCulture);
        }

        return values;
    }
}
