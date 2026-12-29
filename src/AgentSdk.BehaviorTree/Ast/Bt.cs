using System.Diagnostics.CodeAnalysis;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Fluent C# builder DSL for authoring <see cref="BehaviorTreeDefinition"/> genomes
/// with zero-allocation <c>params ReadOnlySpan&lt;T&gt;</c> composite helpers.
/// </summary>
public static class Bt
{
    /// <summary>Creates a <see cref="BehaviorTreeDefinition"/> with named nodes.</summary>
    public static BehaviorTreeDefinition Tree(
        string id,
        BehaviorNode root,
        IReadOnlyDictionary<string, BehaviorNode>? nodes = null,
        string version = "1.0.0",
        string? parentFlowHash = null,
        string? doc = null,
        BehaviorLimits? limits = null) => new()
        {
            Id = id,
            Version = version,
            ParentFlowHash = parentFlowHash,
            Doc = doc,
            Root = root,
            Nodes = nodes is null
                ? new Dictionary<string, BehaviorNode>(StringComparer.Ordinal)
                : new Dictionary<string, BehaviorNode>(nodes, StringComparer.Ordinal),
            Limits = limits ?? new BehaviorLimits(),
        };

    /// <summary>Creates a <see cref="BehaviorTreeDefinition"/> using tuple node declarations.</summary>
    public static BehaviorTreeDefinition Tree(
        string id,
        BehaviorNode root,
        params ReadOnlySpan<(string Name, BehaviorNode Node)> nodes)
    {
        Dictionary<string, BehaviorNode> map = new(nodes.Length, StringComparer.Ordinal);
        foreach ((string name, BehaviorNode node) in nodes)
        {
            map[name] = node;
        }

        return new BehaviorTreeDefinition
        {
            Id = id,
            Root = root,
            Nodes = map,
        };
    }

    /// <summary>Creates a priority/reactive <see cref="SelectNode"/>.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Standard Behavior Tree selector builder method.")]
    public static SelectNode Select(params ReadOnlySpan<BehaviorChild> children) => new()
    {
        Children = children.ToArray(),
    };

    /// <summary>Creates a named <see cref="SelectNode"/> with optional scoped counters.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Standard Behavior Tree selector builder method.")]
    public static SelectNode Select(
        string? id = null,
        string? doc = null,
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts = null,
        params BehaviorChild[] children) => new()
        {
            Id = id,
            Doc = doc,
            Counts = counts,
            Children = children,
        };

    /// <summary>Creates a sequential <see cref="FallbackNode"/>.</summary>
    public static FallbackNode Fallback(params ReadOnlySpan<BehaviorChild> children) => new()
    {
        Children = children.ToArray(),
    };

    /// <summary>Creates a <see cref="FallbackNode"/> with optional id, counters, and fallback target.</summary>
    public static FallbackNode Fallback(
        string? id = null,
        string? doc = null,
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts = null,
        NextTarget? otherwise = null,
        params BehaviorChild[] children) => new()
        {
            Id = id,
            Doc = doc,
            Counts = counts,
            Otherwise = otherwise,
            Children = children,
        };

    /// <summary>Creates an ordered <see cref="SequenceNode"/>.</summary>
    public static SequenceNode Sequence(params ReadOnlySpan<BehaviorChild> children) => new()
    {
        Children = children.ToArray(),
    };

    /// <summary>Creates a <see cref="SequenceNode"/> with optional id, counters, and failure target.</summary>
    public static SequenceNode Sequence(
        string? id = null,
        string? doc = null,
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts = null,
        NextTarget? onFail = null,
        params BehaviorChild[] children) => new()
        {
            Id = id,
            Doc = doc,
            Counts = counts,
            OnFail = onFail,
            Children = children,
        };

    /// <summary>Creates a concurrent <see cref="ParallelNode"/>.</summary>
    public static ParallelNode Parallel(
        ParallelJoinMode join = ParallelJoinMode.All,
        int quorum = 0,
        string? id = null,
        string? doc = null,
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts = null,
        string? spendOnFail = null,
        NextTarget? onFail = null,
        params BehaviorChild[] children) => new()
        {
            Id = id,
            Doc = doc,
            Counts = counts,
            Join = join,
            Quorum = quorum,
            SpendOnFail = spendOnFail,
            OnFail = onFail,
            Children = children,
        };

    /// <summary>Creates an <see cref="AgentNode"/> leaf.</summary>
    public static AgentNode Agent(
        string agentSlug,
        string? id = null,
        string sessionMode = "spawn",
        string? promptTemplate = null,
        bool mutatesWorkspace = false,
        IReadOnlyList<string>? producesArtifacts = null,
        IReadOnlyList<string>? requiresGates = null,
        string doneCue = "work.ok",
        string? failCue = "work.fail",
        string? spendOnFail = null,
        NextTarget? onFail = null,
        string? doc = null,
        NodePlacementSpec? placement = null) => new()
        {
            Id = id,
            Doc = doc,
            AgentSlug = agentSlug,
            SessionMode = sessionMode,
            PromptTemplate = promptTemplate,
            MutatesWorkspace = mutatesWorkspace,
            ProducesArtifacts = producesArtifacts,
            RequiresGates = requiresGates,
            DoneCue = doneCue,
            FailCue = failCue,
            SpendOnFail = spendOnFail,
            OnFail = onFail,
            Placement = placement,
        };

    /// <summary>Creates a deterministic <see cref="GateNode"/> leaf.</summary>
    public static GateNode Gate(
        string gateName,
        string? id = null,
        IReadOnlyList<string>? requiresGates = null,
        string passCue = "verify.pass",
        string failCue = "verify.fail",
        bool markGateOnPass = true,
        bool clearGatesOnFail = false,
        string? spendOnFail = null,
        NextTarget? onFail = null,
        string? doc = null,
        NodePlacementSpec? placement = null) => new()
        {
            Id = id,
            Doc = doc,
            GateName = gateName,
            RequiresGates = requiresGates,
            PassCue = passCue,
            FailCue = failCue,
            MarkGateOnPass = markGateOnPass,
            ClearGatesOnFail = clearGatesOnFail,
            SpendOnFail = spendOnFail,
            OnFail = onFail,
            Placement = placement,
        };

    /// <summary>Creates a parking <see cref="AwaitNode"/> leaf with nested decision rules.</summary>
    public static AwaitNode Await(
        string? gateName = null,
        string? reason = null,
        string? id = null,
        IReadOnlyList<string>? requiresGates = null,
        NextTarget? otherwise = null,
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts = null,
        string? doc = null,
        params RuleNode[] branches) => new()
        {
            Id = id,
            Doc = doc,
            Counts = counts,
            GateName = gateName,
            Reason = reason,
            RequiresGates = requiresGates,
            Branches = branches,
            Otherwise = otherwise,
        };

    /// <summary>Creates a guarded <see cref="RuleNode"/> branch.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Matches the declarative Behavior Tree DSL.")]
    public static RuleNode When(
        CuePattern cue,
        NextTarget then,
        string? guard = null,
        IReadOnlyList<string>? spends = null,
        OnceScope once = OnceScope.None,
        bool byOwner = false,
        string? requiredArtifact = null,
        IReadOnlyList<string>? requiresGates = null,
        string? markGatePassed = null,
        bool clearPassedGates = false,
        decimal? budgetCostUsd = null,
        string? reason = null,
        string? id = null,
        string? doc = null) => new()
        {
            Id = id,
            Doc = doc,
            When = cue,
            Guard = guard,
            Spends = spends,
            Once = once,
            ByOwner = byOwner,
            RequiredArtifact = requiredArtifact,
            RequiresGates = requiresGates,
            MarkGatePassed = markGatePassed,
            ClearPassedGates = clearPassedGates,
            BudgetCostUsd = budgetCostUsd,
            Then = then,
            Reason = reason,
        };

    /// <summary>Creates a <see cref="UseNode"/> instantiating a shared named subtree.</summary>
    public static UseNode Use(string target, string? id = null) => new()
    {
        Id = id,
        Target = target,
    };

    /// <summary>Creates an immediate <see cref="DirectiveNode"/>.</summary>
    public static DirectiveNode Directive(
        NextTarget then,
        IReadOnlyList<string>? spends = null,
        string? markGatePassed = null,
        bool clearPassedGates = false,
        string? reason = null,
        string? id = null) => new()
        {
            Id = id,
            Then = then,
            Spends = spends,
            MarkGatePassed = markGatePassed,
            ClearPassedGates = clearPassedGates,
            Reason = reason,
        };

    /// <summary>Creates a <see cref="BehaviorCountSpec"/> budget declaration.</summary>
    public static BehaviorCountSpec Count(
        int cap,
        CountScope scope = CountScope.Node,
        NextTarget? exhausted = null,
        string? exhaustedReason = null) => new()
        {
            Cap = cap,
            Scope = scope,
            Exhausted = exhausted ?? FlowDirective.Escalate,
            ExhaustedReason = exhaustedReason,
        };

    /// <summary>Creates a single-entry count dictionary for concise C# authoring.</summary>
    public static IReadOnlyDictionary<string, BehaviorCountSpec> Counts(
        params ReadOnlySpan<(string Name, BehaviorCountSpec Spec)> entries)
    {
        Dictionary<string, BehaviorCountSpec> map = new(entries.Length, StringComparer.Ordinal);
        foreach ((string name, BehaviorCountSpec spec) in entries)
        {
            map[name] = spec;
        }

        return map;
    }
}
