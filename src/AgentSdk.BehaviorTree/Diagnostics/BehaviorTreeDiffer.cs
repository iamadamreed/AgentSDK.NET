namespace AgentSdk.BehaviorTree;

/// <summary>
/// Deterministic structural differ comparing two <see cref="BehaviorTreeDefinition"/> genomes by address.
/// </summary>
public static class BehaviorTreeDiffer
{
    /// <summary>
    /// Computes the structural difference between <paramref name="incumbent"/> and <paramref name="candidate"/>.
    /// </summary>
    public static BehaviorDiffReport Diff(BehaviorTreeDefinition incumbent, BehaviorTreeDefinition candidate)
    {
        ArgumentNullException.ThrowIfNull(incumbent);
        ArgumentNullException.ThrowIfNull(candidate);

        Dictionary<string, string> left = FlattenDefinition(incumbent);
        Dictionary<string, string> right = FlattenDefinition(candidate);

        SortedSet<string> allKeys = new(left.Keys, StringComparer.Ordinal);
        allKeys.UnionWith(right.Keys);

        List<BehaviorDiffEntry> entries = [];
        int added = 0;
        int removed = 0;
        int changed = 0;

        foreach (string key in allKeys)
        {
            bool inLeft = left.TryGetValue(key, out string? leftVal);
            bool inRight = right.TryGetValue(key, out string? rightVal);

            if (!inLeft && inRight)
            {
                entries.Add(new BehaviorDiffEntry("Added", key, rightVal!));
                added++;
            }
            else if (inLeft && !inRight)
            {
                entries.Add(new BehaviorDiffEntry("Removed", key, leftVal!));
                removed++;
            }
            else if (!string.Equals(leftVal, rightVal, StringComparison.Ordinal))
            {
                entries.Add(new BehaviorDiffEntry("Changed", key, $"{leftVal} -> {rightVal}"));
                changed++;
            }
        }

        string summary = entries.Count == 0
            ? "No structural changes."
            : $"{added} added, {removed} removed, {changed} changed.";
        return new BehaviorDiffReport(entries.Count > 0, summary, entries);
    }

    private static Dictionary<string, string> FlattenDefinition(BehaviorTreeDefinition def)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal)
        {
            ["@id"] = def.Id,
            ["@version"] = def.Version,
            ["@limits.maxStepsPerTick"] = def.Limits.MaxStepsPerTick.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        if (def.Doc is not null)
        {
            map["@doc"] = def.Doc;
        }

        FlattenNode(def.Root, "root", map);
        foreach (KeyValuePair<string, BehaviorNode> kv in def.Nodes)
        {
            FlattenNode(kv.Value, kv.Key, map);
        }

        return map;
    }

    private static void FlattenNode(BehaviorNode node, string address, Dictionary<string, string> map)
    {
        map[address] = DescribeNode(node);

        if (node.Counts is not null)
        {
            foreach (KeyValuePair<string, BehaviorCountSpec> kv in node.Counts)
            {
                map[$"{address}/counts/{kv.Key}"] =
                    $"cap={kv.Value.Cap},scope={kv.Value.Scope},exhausted={kv.Value.Exhausted.ToTokenString()}";
            }
        }

        if (node is AwaitNode awaitNode)
        {
            for (int i = 0; i < awaitNode.Branches.Count; i++)
            {
                RuleNode rule = awaitNode.Branches[i];
                map[$"{address}#b{i}"] = DescribeNode(rule);
            }

            return;
        }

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
                map[$"{address}/{i}"] = $"ref:{c.RefName}";
            }
            else if (c.InlineNode is not null)
            {
                FlattenNode(c.InlineNode, $"{address}/{i}", map);
            }
        }
    }

    private static string DescribeNode(BehaviorNode node) => node switch
    {
        SelectNode sel => $"select(children={sel.Children.Count})",
        FallbackNode fb => $"fallback(children={fb.Children.Count},otherwise={fb.Otherwise?.ToTokenString()})",
        SequenceNode seq => $"sequence(children={seq.Children.Count},onFail={seq.OnFail?.ToTokenString()})",
        ParallelNode par => $"parallel(join={par.Join},quorum={par.Quorum},children={par.Children.Count},spendOnFail={par.SpendOnFail},onFail={par.OnFail?.ToTokenString()})",
        AgentNode a => $"agent(slug={a.AgentSlug},mode={a.SessionMode},mutates={a.MutatesWorkspace},done={a.DoneCue},fail={a.FailCue},req={JoinOrEmpty(a.RequiresGates)},spend={a.SpendOnFail},onFail={a.OnFail?.ToTokenString()}{FormatPlacement(a.Placement)})",
        GateNode g => $"gate(name={g.GateName},pass={g.PassCue},fail={g.FailCue},mark={g.MarkGateOnPass},clearFail={g.ClearGatesOnFail},req={JoinOrEmpty(g.RequiresGates)},spend={g.SpendOnFail},onFail={g.OnFail?.ToTokenString()}{FormatPlacement(g.Placement)})",
        AwaitNode w => $"await(gate={w.GateName},branches={w.Branches.Count},req={JoinOrEmpty(w.RequiresGates)},otherwise={w.Otherwise?.ToTokenString()})",
        RuleNode r => $"rule(when={string.Join('|', r.When.Values)},guard={r.Guard},byOwner={r.ByOwner},once={r.Once},spends={JoinOrEmpty(r.Spends)},then={r.Then.ToTokenString()})",
        UseNode u => $"use(target={u.Target})",
        DirectiveNode d => $"directive(then={d.Then.ToTokenString()},spends={JoinOrEmpty(d.Spends)},mark={d.MarkGatePassed},clear={d.ClearPassedGates})",
        _ => node.GetType().Name,
    };

    private static string JoinOrEmpty(IReadOnlyList<string>? items) =>
        items is null || items.Count == 0 ? string.Empty : string.Join(',', items);

    private static string FormatPlacement(NodePlacementSpec? placement) =>
        placement is null
            ? string.Empty
            : $",placement=worker={placement.TargetWorkerId}|strict={placement.StrictTarget}|tags={JoinOrEmpty(placement.PlacementTags)}|caps={JoinOrEmpty(placement.RequiredHostCapabilities)}";
}
