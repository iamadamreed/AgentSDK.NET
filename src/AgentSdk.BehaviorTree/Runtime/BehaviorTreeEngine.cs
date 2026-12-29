using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using CompiledGuard = AgentSdk.BehaviorTree.GuardExpressionEvaluator.CompiledGuard;
using CompiledScopeNode = AgentSdk.BehaviorTree.CompiledBehaviorProgram.CompiledScopeNode;
using GuardReadView = AgentSdk.BehaviorTree.GuardExpressionEvaluator.GuardReadView;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Pure, deterministic, zero-I/O Behavior Tree execution engine compiling and running
/// <see cref="BehaviorTreeDefinition"/> genomes.
/// </summary>
public sealed class BehaviorTreeEngine : IBehaviorTreeEngine
{
    private const int MaxStackallocChars = 256;

    private enum NodeOutcome
    {
        Running,
        Succeed,
        Fail,
        Halted,
    }

    private static readonly string[] BuiltInReflexCues = ["ABORT", "CLOCK", "ESCALATE", "PARK", "RESUME"];

    /// <inheritdoc />
    public IBehaviorFlow Compile(BehaviorTreeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        CompiledBehaviorProgram program = CompiledBehaviorProgram.GetOrCompile(definition);
        return new BehaviorFlow(program);
    }

    /// <inheritdoc />
    public (BehaviorState State, IReadOnlyList<BehaviorEffect> Effects) Start(
        BehaviorTreeDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        CompiledBehaviorProgram program = CompiledBehaviorProgram.GetOrCompile(definition);
        return StartCompiled(program, initialBudgetUsd, initialVariables);
    }

    /// <inheritdoc />
    public BehaviorStepResult<BehaviorState> Step(
        BehaviorTreeDefinition definition,
        BehaviorState currentState,
        BehaviorInput input)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentState);
        ArgumentNullException.ThrowIfNull(input);

        CompiledBehaviorProgram program = CompiledBehaviorProgram.GetOrCompile(definition);
        return StepWithTap(program, currentState, input);
    }

    /// <inheritdoc />
    public ChoiceEvaluationResult EvaluateChoice(
        BehaviorTreeDefinition definition,
        BehaviorState currentState,
        BehaviorInput input)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentState);
        ArgumentNullException.ThrowIfNull(input);

        CompiledBehaviorProgram program = CompiledBehaviorProgram.GetOrCompile(definition);
        return EvaluateChoiceCompiled(program, currentState, input);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetLegalCues(
        BehaviorTreeDefinition definition,
        BehaviorState currentState)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentState);

        CompiledBehaviorProgram program = CompiledBehaviorProgram.GetOrCompile(definition);
        return GetLegalCuesCompiled(program, currentState);
    }

    private static BehaviorStepResult<BehaviorState> StepWithTap(
        CompiledBehaviorProgram program,
        BehaviorState currentState,
        BehaviorInput input)
    {
        BehaviorTreeTap? tap = BehaviorTreeTap.Active;
        if (tap is not null)
        {
            return tap.Execute(program.Definition, currentState, input, () => StepCompiled(program, currentState, input));
        }

        return StepCompiled(program, currentState, input);
    }

    private static (BehaviorState State, IReadOnlyList<BehaviorEffect> Effects) StartCompiled(
        CompiledBehaviorProgram program,
        decimal initialBudgetUsd,
        IReadOnlyDictionary<string, string>? initialVariables)
    {
        IReadOnlyDictionary<string, string> variables = initialVariables is null || initialVariables.Count == 0
            ? FrozenDictionary<string, string>.Empty
            : new Dictionary<string, string>(initialVariables, StringComparer.Ordinal);

        BehaviorState seed = new()
        {
            RemainingBudgetUsd = initialBudgetUsd,
            Variables = variables,
            FlowId = program.Definition.Id,
            FlowVersion = program.Definition.Version,
            FlowHash = program.FlowHash,
        };

        StepContext ctx = new(program, seed, new BehaviorInput("__start__"));
        NodeOutcome outcome = EnterNode(program.Definition.Root, "root", program.RootScope, ref ctx);
        if (ctx.BudgetExceeded)
        {
            return (ctx.BuildBudgetExceededState(), ctx.BuildEffects());
        }

        if (outcome == NodeOutcome.Succeed)
        {
            CompleteRun(ref ctx, "done", "root");
        }
        else if (outcome == NodeOutcome.Fail)
        {
            CompleteRun(ref ctx, "failed", "root");
        }

        return (ctx.BuildState(), ctx.BuildEffects());
    }

    private static BehaviorStepResult<BehaviorState> StepCompiled(
        CompiledBehaviorProgram program,
        BehaviorState currentState,
        BehaviorInput input)
    {
        if (ValidateStateOwnership(program, currentState) is { } ownershipError)
        {
            return Reject(currentState, ownershipError, 0);
        }

        if (currentState.IsCompleted)
        {
            return Reject(currentState, "Run is already completed.", 0);
        }

        StepContext ctx = new(program, currentState, input);
        ctx.ApplyInputEnvelope(input);

        if (TryHandleReflexes(program, input, ref ctx, out bool reflexRejected, out string? reflexError))
        {
            return ctx.FinalizeResult(currentState, reflexRejected, reflexError);
        }

        if (ctx.IsParked)
        {
            return Reject(currentState, $"Run is parked; cue '{input.Cue}' is not enabled.", ctx.StepsSpent);
        }

        if (TryHandleActiveLeaves(input, ref ctx, out string? leafGuardError))
        {
            return ctx.FinalizeResult(currentState, rejected: false, rejectionReason: null);
        }

        if (ctx.BudgetExceeded)
        {
            return ctx.BuildBudgetExceededResult();
        }

        string reason = leafGuardError ?? $"Cue '{input.Cue}' is not enabled in the current state.";
        return Reject(currentState, reason, ctx.StepsSpent);
    }

    private static string? ValidateStateOwnership(CompiledBehaviorProgram program, BehaviorState state)
    {
        if (state.FlowId is not null && !string.Equals(state.FlowId, program.Definition.Id, StringComparison.Ordinal))
        {
            return $"State FlowId '{state.FlowId}' does not match definition Id '{program.Definition.Id}'.";
        }

        if (state.FlowVersion is not null && !string.Equals(state.FlowVersion, program.Definition.Version, StringComparison.Ordinal))
        {
            return $"State FlowVersion '{state.FlowVersion}' does not match definition Version '{program.Definition.Version}'.";
        }

        if (state.FlowHash is not null && !string.Equals(state.FlowHash, program.FlowHash, StringComparison.Ordinal))
        {
            return "State FlowHash does not match compiled definition hash.";
        }

        return null;
    }

    private static bool TryHandleReflexes(
        CompiledBehaviorProgram program,
        BehaviorInput input,
        ref StepContext ctx,
        out bool rejected,
        out string? error)
    {
        rejected = false;
        error = null;

        if (program.Definition.Root is SelectNode rootSelect &&
            TryEvaluateRootSelectReflexes(rootSelect, program, ref ctx, out rejected, out error))
        {
            return true;
        }

        return TryHandleBuiltInReflex(input, ref ctx, out rejected, out error);
    }

    private static bool TryEvaluateRootSelectReflexes(
        SelectNode rootSelect,
        CompiledBehaviorProgram program,
        ref StepContext ctx,
        out bool rejected,
        out string? error)
    {
        rejected = false;
        error = null;
        string[] childPaths = program.RootScope.ChildScopePaths;
        for (int i = 0; i < rootSelect.Children.Count; i++)
        {
            BehaviorNode? child = program.ResolveChild(rootSelect.Children[i]);
            if (child is null)
            {
                continue;
            }

            string childPath = (uint)i < (uint)childPaths.Length ? childPaths[i] : $"root/{CompiledBehaviorProgram.FormatSmallInt(i)}";
            program.TryGetScopeNode(childPath, out CompiledScopeNode? childScope);
            bool matched = child switch
            {
                RuleNode rule => TryEvaluateRuleCue(rule, childPath, childScope?.RuleGuard, ref ctx, out bool ok, out error) && SetRejected(ok, out rejected),
                _ when IsReflexSelect(child, program) => TryEvaluateReflexSelect((SelectNode)child, childPath, childScope, ref ctx, out bool ok, out error) && SetRejected(ok, out rejected),
                _ => false,
            };
            if (matched)
            {
                return true;
            }

            if (child is not RuleNode && !IsReflexSelect(child, program))
            {
                break;
            }
        }

        return false;
    }

    private static bool SetRejected(bool accepted, out bool rejected)
    {
        rejected = !accepted;
        return true;
    }

    private static bool TryEvaluateReflexSelect(
        SelectNode select,
        string scopePath,
        CompiledScopeNode? selectScope,
        ref StepContext ctx,
        out bool accepted,
        out string? error)
    {
        accepted = false;
        error = null;
        string? firstGuardError = null;
        string[]? childPaths = selectScope?.ChildScopePaths;
        for (int i = 0; i < select.Children.Count; i++)
        {
            if (ctx.Program.ResolveChild(select.Children[i]) is not RuleNode rule)
            {
                continue;
            }

            string rulePath = childPaths is not null && (uint)i < (uint)childPaths.Length
                ? childPaths[i]
                : $"{scopePath}/{CompiledBehaviorProgram.FormatSmallInt(i)}";
            ctx.Program.TryGetScopeNode(rulePath, out CompiledScopeNode? ruleScope);
            if (TryEvaluateRuleCue(rule, rulePath, ruleScope?.RuleGuard, ref ctx, out bool ok, out string? err))
            {
                if (ok)
                {
                    accepted = true;
                    return true;
                }

                firstGuardError ??= err;
            }
        }

        if (firstGuardError is not null)
        {
            error = firstGuardError;
            return true;
        }

        return false;
    }

    private static bool TryHandleBuiltInReflex(
        BehaviorInput input,
        ref StepContext ctx,
        out bool rejected,
        out string? error)
    {
        rejected = false;
        error = null;

        switch (input.Cue)
        {
            case "PARK":
                if (ctx.IsParked)
                {
                    rejected = true;
                    error = "Run is already parked.";
                    return true;
                }

                ParkRun(ref ctx, "Paused by operator.");
                return true;

            case "RESUME":
                if (!ctx.IsParked)
                {
                    rejected = true;
                    error = "Run is not parked.";
                    return true;
                }

                ResumeRun(ref ctx);
                return true;

            case "ABORT":
                CompleteRun(ref ctx, "aborted", "ABORT");
                return true;

            case "ESCALATE":
                EscalateRun(ref ctx, "Escalated by cue.", "ESCALATE");
                return true;

            case "CLOCK":
                ctx.ChargeStep();
                ctx.RecordAddress("CLOCK");
                return true;

            default:
                return false;
        }
    }

    private static bool TryHandleActiveLeaves(
        BehaviorInput input,
        ref StepContext ctx,
        out string? firstGuardError)
    {
        firstGuardError = null;
        int leafCount = ctx.ActiveLeafCount;

        for (int i = 0; i < leafCount; i++)
        {
            ActiveLeafCursor cursor = ctx.GetActiveLeaf(i);
            if (input.TargetNodeId is not null &&
                !string.Equals(cursor.LeafId, input.TargetNodeId, StringComparison.Ordinal))
            {
                continue;
            }

            ctx.Program.TryGetScopeNode(cursor.ScopePath, out CompiledScopeNode? scopeNode);
            BehaviorNode? node = scopeNode?.Node ?? ctx.Program.ResolveNodeAtScope(cursor.ScopePath);
            if (node is null)
            {
                continue;
            }

            if (TryResolveLeafEvent(node, scopeNode, cursor, input, ref ctx, out string? guardErr))
            {
                return true;
            }

            if (ctx.BudgetExceeded)
            {
                return false;
            }

            firstGuardError ??= guardErr;
        }

        return false;
    }

    private static bool TryResolveLeafEvent(
        BehaviorNode node,
        CompiledScopeNode? scopeNode,
        ActiveLeafCursor cursor,
        BehaviorInput input,
        ref StepContext ctx,
        out string? guardError)
    {
        guardError = null;
        return node switch
        {
            AgentNode agent => TryResolveAgent(agent, scopeNode, cursor, input, ref ctx),
            GateNode gate => TryResolveGate(gate, scopeNode, cursor, input, ref ctx),
            AwaitNode awaitNode => TryResolveAwait(awaitNode, scopeNode, cursor, ref ctx, out guardError),
            _ => false,
        };
    }

    private static bool TryResolveAgent(
        AgentNode agent,
        CompiledScopeNode? scopeNode,
        ActiveLeafCursor cursor,
        BehaviorInput input,
        ref StepContext ctx)
    {
        if (string.Equals(input.Cue, agent.DoneCue, StringComparison.Ordinal))
        {
            ctx.ChargeStep();
            ctx.RecordAddress(cursor.LeafId, scopeNode?.CachedDisplayIdArray);
            if (agent.MutatesWorkspace)
            {
                ctx.ClearPassedGates();
            }

            if (agent.ProducesArtifacts is not null)
            {
                for (int i = 0; i < agent.ProducesArtifacts.Count; i++)
                {
                    ctx.AddArtifact(agent.ProducesArtifacts[i]);
                }
            }

            ctx.RemoveActiveLeaf(cursor);
            PropagateOutcome(cursor.ScopePath, scopeNode, NodeOutcome.Succeed, ref ctx);
            return true;
        }

        if (agent.FailCue is not null && string.Equals(input.Cue, agent.FailCue, StringComparison.Ordinal))
        {
            ctx.ChargeStep();
            ctx.RecordAddress(cursor.LeafId, scopeNode?.CachedDisplayIdArray);
            ctx.RemoveActiveLeaf(cursor);
            HandleFailure(cursor.ScopePath, scopeNode, agent.SpendOnFail, agent.OnFail, ref ctx);
            return true;
        }

        return false;
    }

    private static bool TryResolveGate(
        GateNode gate,
        CompiledScopeNode? scopeNode,
        ActiveLeafCursor cursor,
        BehaviorInput input,
        ref StepContext ctx)
    {
        if (string.Equals(input.Cue, gate.PassCue, StringComparison.Ordinal))
        {
            ctx.ChargeStep();
            ctx.RecordAddress(cursor.LeafId, scopeNode?.CachedDisplayIdArray);
            if (gate.MarkGateOnPass)
            {
                ctx.AddPassedGate(gate.GateName);
            }

            ctx.RemoveActiveLeaf(cursor);
            PropagateOutcome(cursor.ScopePath, scopeNode, NodeOutcome.Succeed, ref ctx);
            return true;
        }

        if (string.Equals(input.Cue, gate.FailCue, StringComparison.Ordinal))
        {
            ctx.ChargeStep();
            ctx.RecordAddress(cursor.LeafId, scopeNode?.CachedDisplayIdArray);
            if (gate.ClearGatesOnFail)
            {
                ctx.ClearPassedGates();
            }

            ctx.RemoveActiveLeaf(cursor);
            HandleFailure(cursor.ScopePath, scopeNode, gate.SpendOnFail, gate.OnFail, ref ctx);
            return true;
        }

        return false;
    }

    private static bool TryResolveAwait(
        AwaitNode awaitNode,
        CompiledScopeNode? scopeNode,
        ActiveLeafCursor cursor,
        ref StepContext ctx,
        out string? guardError)
    {
        guardError = null;
        string[]? branchAddrs = scopeNode?.BranchRuleAddresses;
        CompiledGuard?[]? branchGuards = scopeNode?.BranchGuards;

        for (int i = 0; i < awaitNode.Branches.Count; i++)
        {
            RuleNode branch = awaitNode.Branches[i];
            if (!branch.When.Matches(ctx.Input.Cue))
            {
                continue;
            }

            string ruleAddr = branchAddrs is not null && (uint)i < (uint)branchAddrs.Length
                ? branchAddrs[i]
                : $"{cursor.ScopePath}#b{CompiledBehaviorProgram.FormatSmallInt(i)}";
            CompiledGuard? compiledGuard = branchGuards is not null && (uint)i < (uint)branchGuards.Length
                ? branchGuards[i]
                : null;

            if (CheckRuleGuards(branch, ruleAddr, compiledGuard, ref ctx, out string? err))
            {
                ctx.RemoveActiveLeaf(cursor);
                FireRule(branch, ruleAddr, cursor.ScopePath, ref ctx);
                return true;
            }

            guardError ??= err;
        }

        if (guardError is null && awaitNode.Otherwise is { } otherwise)
        {
            ctx.ChargeStep();
            ctx.RecordAddress(cursor.LeafId, scopeNode?.CachedDisplayIdArray);
            ctx.RemoveActiveLeaf(cursor);
            ExecuteTarget(otherwise, cursor.ScopePath, ref ctx, reason: null);
            return true;
        }

        return false;
    }

    private static bool TryEvaluateRuleCue(
        RuleNode rule,
        string rulePath,
        CompiledGuard? compiledGuard,
        ref StepContext ctx,
        out bool accepted,
        out string? error)
    {
        accepted = false;
        error = null;
        if (!rule.When.Matches(ctx.Input.Cue))
        {
            return false;
        }

        if (!CheckRuleGuards(rule, rulePath, compiledGuard, ref ctx, out error))
        {
            return true;
        }

        FireRule(rule, rulePath, rulePath, ref ctx);
        accepted = true;
        return true;
    }

    private static bool CheckRuleGuards(
        RuleNode rule,
        string ruleKey,
        CompiledGuard? compiledGuard,
        ref StepContext ctx,
        out string? error)
    {
        ctx.ChargeStep();
        if (ctx.BudgetExceeded)
        {
            error = "Engine step budget exceeded.";
            return false;
        }

        if (rule.Once != OnceScope.None && ctx.HasFiredOnce(ruleKey))
        {
            error = $"Rule '{ruleKey}' has already fired.";
            return false;
        }

        if (rule.ByOwner && !ctx.Input.IsOwner)
        {
            error = "Rule requires owner authority.";
            return false;
        }

        if (rule.RequiredArtifact is not null && !ctx.HasArtifact(rule.RequiredArtifact))
        {
            error = $"Required artifact '{rule.RequiredArtifact}' is missing.";
            return false;
        }

        if (!HasAllGates(ctx.ReadPassedGates, rule.RequiresGates, out string? missingGate))
        {
            error = $"Required gate '{missingGate}' has not passed.";
            return false;
        }

        return rule.Guard is null
            ? (error = null) is null
            : EvaluateRuleGuardExpression(rule.Guard, compiledGuard, ref ctx, out error);
    }

    private static bool EvaluateRuleGuardExpression(
        string guard,
        CompiledGuard? compiledGuard,
        ref StepContext ctx,
        out string? error)
    {
        int spent = ctx.StepsSpent;
        GuardReadView readView = ctx.BuildGuardReadView();
        bool ok;
        bool guardResult;
        string? evalError;

        if (compiledGuard is not null)
        {
            ok = GuardExpressionEvaluator.TryEvaluate(
                compiledGuard,
                in readView,
                ctx.Input,
                ref spent,
                ctx.MaxSteps,
                out guardResult,
                out evalError);
        }
        else if (ctx.Program.CompiledGuards.TryGetValue(guard, out CompiledGuard? cached))
        {
            ok = GuardExpressionEvaluator.TryEvaluate(
                cached,
                in readView,
                ctx.Input,
                ref spent,
                ctx.MaxSteps,
                out guardResult,
                out evalError);
        }
        else
        {
            ok = GuardExpressionEvaluator.TryEvaluate(
                guard,
                in readView,
                ctx.Input,
                ref spent,
                ctx.MaxSteps,
                out guardResult,
                out evalError);
        }

        ctx.StepsSpent = spent;
        if (spent > ctx.MaxSteps)
        {
            ctx.MarkBudgetExceeded();
            error = "Engine step budget exceeded.";
            return false;
        }

        if (!ok || !guardResult)
        {
            error = evalError ?? $"Guard '{guard}' evaluated to false.";
            return false;
        }

        error = null;
        return true;
    }

    private static void FireRule(RuleNode rule, string ruleKey, string originScope, ref StepContext ctx)
    {
        ctx.RecordAddress(ctx.Program.ResolveDisplayId(ruleKey, rule));
        if (rule.Once != OnceScope.None)
        {
            ctx.AddFiredOnce(ruleKey);
        }

        if (rule.BudgetCostUsd is { } cost && cost > 0m)
        {
            ctx.RemainingBudgetUsd -= cost;
        }

        if (rule.ClearPassedGates)
        {
            ctx.ClearPassedGates();
        }

        if (rule.MarkGatePassed is not null)
        {
            ctx.AddPassedGate(rule.MarkGatePassed);
        }

        if (TrySpendCounts(rule.Spends, ref ctx, out NextTarget exhaustedTarget, out string? exhaustedReason))
        {
            ExecuteTarget(exhaustedTarget, originScope, ref ctx, exhaustedReason);
            return;
        }

        ExecuteTarget(rule.Then, originScope, ref ctx, rule.Reason);
    }

    private static void HandleFailure(
        string scopePath,
        CompiledScopeNode? scopeNode,
        string? spendOnFail,
        NextTarget? onFail,
        ref StepContext ctx)
    {
        if (spendOnFail is not null &&
            TrySpendCount(spendOnFail, ref ctx, out NextTarget exhaustedTarget, out string? exhaustedReason))
        {
            ExecuteTarget(exhaustedTarget, scopePath, ref ctx, exhaustedReason);
            return;
        }

        if (onFail is { } failTarget)
        {
            ExecuteTarget(failTarget, scopePath, ref ctx, reason: null);
            return;
        }

        PropagateOutcome(scopePath, scopeNode, NodeOutcome.Fail, ref ctx);
    }

    private static bool TrySpendCounts(
        IReadOnlyList<string>? countNames,
        ref StepContext ctx,
        out NextTarget exhaustedTarget,
        out string? exhaustedReason)
    {
        exhaustedTarget = default;
        exhaustedReason = null;
        if (countNames is null)
        {
            return false;
        }

        for (int i = 0; i < countNames.Count; i++)
        {
            if (TrySpendCount(countNames[i], ref ctx, out exhaustedTarget, out exhaustedReason))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TrySpendCount(
        string name,
        ref StepContext ctx,
        out NextTarget exhaustedTarget,
        out string? exhaustedReason)
    {
        exhaustedTarget = default;
        exhaustedReason = null;

        int next = ctx.IncrementCount(name);

        if (ctx.Program.DeclaredCounts.TryGetValue(name, out BehaviorCountSpec? spec) && next > spec.Cap)
        {
            exhaustedTarget = spec.Exhausted;
            exhaustedReason = spec.ExhaustedReason ?? $"Budget counter '{name}' exhausted ({next}/{spec.Cap}).";
            return true;
        }

        return false;
    }

    private static void ExecuteTarget(NextTarget target, string originScope, ref StepContext ctx, string? reason)
    {
        if (ctx.BudgetExceeded)
        {
            return;
        }

        if (target.IsNodeRef)
        {
            JumpToNamedNode(target.TargetNodeName!, originScope, ref ctx);
            return;
        }

        switch (target.Directive)
        {
            case FlowDirective.Succeed:
                PropagateOutcome(originScope, childScopeNode: null, NodeOutcome.Succeed, ref ctx);
                break;
            case FlowDirective.Fail:
                PropagateOutcome(originScope, childScopeNode: null, NodeOutcome.Fail, ref ctx);
                break;
            case FlowDirective.Retry:
                RetryNode(originScope, ref ctx);
                break;
            case FlowDirective.Park:
                ParkRun(ref ctx, reason ?? "Parked by rule.");
                break;
            case FlowDirective.Resume:
                ResumeRun(ref ctx);
                break;
            case FlowDirective.Complete:
                CompleteRun(ref ctx, "done", ctx.Program.ResolveDisplayId(originScope));
                break;
            case FlowDirective.Abort:
                CompleteRun(ref ctx, "aborted", ctx.Program.ResolveDisplayId(originScope));
                break;
            case FlowDirective.Escalate:
            default:
                EscalateRun(ref ctx, reason ?? "Escalated by flow.", ctx.Program.ResolveDisplayId(originScope));
                break;
        }
    }

    private static void JumpToNamedNode(string targetName, string originScope, ref StepContext ctx)
    {
        string targetPath = ctx.Program.FindBestJumpScopePath(originScope, targetName);
        ctx.Program.TryGetScopeNode(targetPath, out CompiledScopeNode? targetScope);
        BehaviorNode? targetNode = targetScope?.Node ?? ctx.Program.ResolveNodeAtScope(targetPath);
        if (targetNode is null)
        {
            EscalateRun(ref ctx, $"Unknown jump target '{targetName}'.", targetName);
            return;
        }

        ReadOnlySpan<char> lca = FindLowestCommonAncestor(originScope.AsSpan(), targetPath.AsSpan());
        ResetExitedScope(lca, originScope, targetPath, ref ctx);
        SetAncestorCompositeProgress(targetPath, targetScope, ref ctx);

        NodeOutcome outcome = EnterNode(targetNode, targetPath, targetScope, ref ctx);
        if (outcome is NodeOutcome.Succeed or NodeOutcome.Fail)
        {
            PropagateOutcome(targetPath, targetScope, outcome, ref ctx);
        }
    }

    private static void RetryNode(string originScope, ref StepContext ctx)
    {
        ctx.Program.TryGetScopeNode(originScope, out CompiledScopeNode? scopeNode);
        BehaviorNode? node = scopeNode?.Node ?? ctx.Program.ResolveNodeAtScope(originScope);
        if (node is null)
        {
            EscalateRun(ref ctx, $"Cannot retry unknown scope '{originScope}'.", originScope);
            return;
        }

        ctx.ClearActiveLeavesUnder(originScope.AsSpan());
        NodeOutcome outcome = EnterNode(node, originScope, scopeNode, ref ctx);
        if (outcome is NodeOutcome.Succeed or NodeOutcome.Fail)
        {
            PropagateOutcome(originScope, scopeNode, outcome, ref ctx);
        }
    }

    private static NodeOutcome EnterNode(BehaviorNode node, string scopePath, CompiledScopeNode? scopeNode, ref StepContext ctx)
    {
        ctx.ChargeStep();
        if (ctx.BudgetExceeded)
        {
            return NodeOutcome.Halted;
        }

        string displayId = scopeNode?.DisplayId ?? ctx.Program.ResolveDisplayId(scopePath, node);
        ctx.RecordAddress(displayId, scopeNode?.CachedDisplayIdArray);

        return node switch
        {
            AgentNode agent => EnterAgent(agent, scopePath, scopeNode, displayId, ref ctx),
            GateNode gate => EnterGate(gate, scopePath, scopeNode, displayId, ref ctx),
            AwaitNode awaitNode => EnterAwait(awaitNode, scopePath, scopeNode, displayId, ref ctx),
            DirectiveNode directive => EnterDirective(directive, scopePath, ref ctx),
            UseNode use => EnterUse(use, scopePath, scopeNode, ref ctx),
            SequenceNode seq => EnterSequence(seq, scopePath, scopeNode, 0, ref ctx),
            FallbackNode fb => EnterFallback(fb, scopePath, scopeNode, 0, ref ctx),
            SelectNode sel => EnterSelect(sel, scopePath, scopeNode, 0, ref ctx),
            ParallelNode par => EnterParallel(par, scopePath, scopeNode, ref ctx),
            RuleNode => NodeOutcome.Fail,
            _ => NodeOutcome.Fail,
        };
    }

    private static NodeOutcome EnterAgent(
        AgentNode agent,
        string scopePath,
        CompiledScopeNode? scopeNode,
        string displayId,
        ref StepContext ctx)
    {
        if (agent.MutatesWorkspace)
        {
            ctx.ClearPassedGates();
        }

        if (scopeNode is not null)
        {
            ctx.AddActiveLeaf(scopeNode.CachedCursor, scopeNode.SingleLeafArray);
            ctx.AddCachedEffects(scopeNode.CachedEnterEffects);
        }
        else
        {
            ctx.AddActiveLeaf(new ActiveLeafCursor(displayId, scopePath, IsAgentLeaf: true, MutatesWorkspace: agent.MutatesWorkspace), null);
            ctx.AddEffect(new SpawnAgentEffect(agent.AgentSlug, displayId, agent.PromptTemplate, agent.SessionMode, agent.Placement));
        }

        return NodeOutcome.Running;
    }

    private static NodeOutcome EnterGate(
        GateNode gate,
        string scopePath,
        CompiledScopeNode? scopeNode,
        string displayId,
        ref StepContext ctx)
    {
        if (scopeNode is not null)
        {
            ctx.AddActiveLeaf(scopeNode.CachedCursor, scopeNode.SingleLeafArray);
            ctx.AddCachedEffects(scopeNode.CachedEnterEffects);
        }
        else
        {
            ctx.AddActiveLeaf(new ActiveLeafCursor(displayId, scopePath, IsAgentLeaf: false, MutatesWorkspace: false), null);
            ctx.AddEffect(new EvaluateGateEffect(gate.GateName, displayId, gate.Placement));
        }

        return NodeOutcome.Running;
    }

    private static NodeOutcome EnterAwait(
        AwaitNode awaitNode,
        string scopePath,
        CompiledScopeNode? scopeNode,
        string displayId,
        ref StepContext ctx)
    {
        if (scopeNode is not null)
        {
            ctx.AddActiveLeaf(scopeNode.CachedCursor, scopeNode.SingleLeafArray);
            ctx.AddCachedEffects(scopeNode.CachedEnterEffects);
        }
        else
        {
            ctx.AddActiveLeaf(new ActiveLeafCursor(displayId, scopePath, IsAgentLeaf: false, MutatesWorkspace: false), null);
            if (awaitNode.GateName is not null)
            {
                ctx.AddEffect(new EvaluateGateEffect(awaitNode.GateName, displayId));
            }
            else
            {
                ctx.AddEffect(new ParkForHumanEffect(awaitNode.Reason ?? "Awaiting input.", displayId));
            }
        }

        return NodeOutcome.Running;
    }

    private static NodeOutcome EnterDirective(DirectiveNode directive, string scopePath, ref StepContext ctx)
    {
        if (directive.ClearPassedGates)
        {
            ctx.ClearPassedGates();
        }

        if (directive.MarkGatePassed is not null)
        {
            ctx.AddPassedGate(directive.MarkGatePassed);
        }

        if (TrySpendCounts(directive.Spends, ref ctx, out NextTarget exhaustedTarget, out string? exhaustedReason))
        {
            ExecuteTarget(exhaustedTarget, scopePath, ref ctx, exhaustedReason);
            return NodeOutcome.Halted;
        }

        if (!directive.TargetIsOutcomeOnly())
        {
            ExecuteTarget(directive.Then, scopePath, ref ctx, directive.Reason);
            return NodeOutcome.Halted;
        }

        return directive.Then.Directive == FlowDirective.Succeed ? NodeOutcome.Succeed : NodeOutcome.Fail;
    }

    private static NodeOutcome EnterUse(UseNode use, string scopePath, CompiledScopeNode? scopeNode, ref StepContext ctx)
    {
        if (!ctx.Program.NamedNodes.TryGetValue(use.Target, out BehaviorNode? target))
        {
            EscalateRun(ref ctx, $"Unknown Use target '{use.Target}'.", use.Target);
            return NodeOutcome.Halted;
        }

        string childPath = scopeNode is not null && scopeNode.ChildScopePaths.Length > 0
            ? scopeNode.ChildScopePaths[0]
            : $"{scopePath}~{use.Target}";
        ctx.Program.TryGetScopeNode(childPath, out CompiledScopeNode? childScope);
        return EnterNode(target, childPath, childScope, ref ctx);
    }

    private static NodeOutcome EnterSequence(
        SequenceNode seq,
        string scopePath,
        CompiledScopeNode? scopeNode,
        int startIndex,
        ref StepContext ctx)
    {
        string[]? childPaths = scopeNode?.ChildScopePaths;
        for (int i = startIndex; i < seq.Children.Count; i++)
        {
            BehaviorNode? child = ctx.Program.ResolveChild(seq.Children[i]);
            if (child is null)
            {
                return FinishSequenceFail(seq, scopePath, ref ctx);
            }

            ctx.SetCompositeProgress(scopePath, CompiledBehaviorProgram.FormatSmallInt(i));
            string childPath = childPaths is not null && (uint)i < (uint)childPaths.Length
                ? childPaths[i]
                : $"{scopePath}/{CompiledBehaviorProgram.FormatSmallInt(i)}";
            ctx.Program.TryGetScopeNode(childPath, out CompiledScopeNode? childScope);
            NodeOutcome outcome = EnterNode(child, childPath, childScope, ref ctx);
            if (outcome is NodeOutcome.Running or NodeOutcome.Halted)
            {
                return outcome;
            }

            if (outcome == NodeOutcome.Fail)
            {
                return FinishSequenceFail(seq, scopePath, ref ctx);
            }
        }

        ctx.RemoveCompositeProgress(scopePath);
        ResetNodeCountsAndOnce(seq, scopePath, ref ctx);
        return NodeOutcome.Succeed;
    }

    private static NodeOutcome FinishSequenceFail(SequenceNode seq, string scopePath, ref StepContext ctx)
    {
        ctx.RemoveCompositeProgress(scopePath);
        ResetNodeCountsAndOnce(seq, scopePath, ref ctx);
        if (seq.OnFail is { } onFail)
        {
            ExecuteTarget(onFail, scopePath, ref ctx, reason: null);
            return NodeOutcome.Halted;
        }

        return NodeOutcome.Fail;
    }

    private static NodeOutcome EnterFallback(
        FallbackNode fb,
        string scopePath,
        CompiledScopeNode? scopeNode,
        int startIndex,
        ref StepContext ctx)
    {
        string[]? childPaths = scopeNode?.ChildScopePaths;
        for (int i = startIndex; i < fb.Children.Count; i++)
        {
            BehaviorNode? child = ctx.Program.ResolveChild(fb.Children[i]);
            if (child is null)
            {
                continue;
            }

            ctx.SetCompositeProgress(scopePath, CompiledBehaviorProgram.FormatSmallInt(i));
            string childPath = childPaths is not null && (uint)i < (uint)childPaths.Length
                ? childPaths[i]
                : $"{scopePath}/{CompiledBehaviorProgram.FormatSmallInt(i)}";
            ctx.Program.TryGetScopeNode(childPath, out CompiledScopeNode? childScope);
            NodeOutcome outcome = EnterNode(child, childPath, childScope, ref ctx);
            if (outcome is NodeOutcome.Running or NodeOutcome.Halted)
            {
                return outcome;
            }

            if (outcome == NodeOutcome.Succeed)
            {
                ctx.RemoveCompositeProgress(scopePath);
                ResetNodeCountsAndOnce(fb, scopePath, ref ctx);
                return NodeOutcome.Succeed;
            }
        }

        ctx.RemoveCompositeProgress(scopePath);
        ResetNodeCountsAndOnce(fb, scopePath, ref ctx);
        if (fb.Otherwise is { } otherwise)
        {
            ExecuteTarget(otherwise, scopePath, ref ctx, reason: null);
            return NodeOutcome.Halted;
        }

        return NodeOutcome.Fail;
    }

    private static NodeOutcome EnterSelect(
        SelectNode sel,
        string scopePath,
        CompiledScopeNode? scopeNode,
        int startIndex,
        ref StepContext ctx)
    {
        bool skipLeadingReflex = string.Equals(scopePath, "root", StringComparison.Ordinal);
        string[]? childPaths = scopeNode?.ChildScopePaths;
        for (int i = startIndex; i < sel.Children.Count; i++)
        {
            BehaviorNode? child = ctx.Program.ResolveChild(sel.Children[i]);
            if (child is null)
            {
                continue;
            }

            if (skipLeadingReflex && (child is RuleNode || IsReflexSelect(child, ctx.Program)))
            {
                continue;
            }

            skipLeadingReflex = false;
            ctx.SetCompositeProgress(scopePath, CompiledBehaviorProgram.FormatSmallInt(i));
            string childPath = childPaths is not null && (uint)i < (uint)childPaths.Length
                ? childPaths[i]
                : $"{scopePath}/{CompiledBehaviorProgram.FormatSmallInt(i)}";
            ctx.Program.TryGetScopeNode(childPath, out CompiledScopeNode? childScope);
            NodeOutcome outcome = EnterNode(child, childPath, childScope, ref ctx);
            if (outcome is NodeOutcome.Running or NodeOutcome.Succeed or NodeOutcome.Halted)
            {
                return outcome;
            }
        }

        ctx.RemoveCompositeProgress(scopePath);
        return NodeOutcome.Fail;
    }

    private static NodeOutcome EnterParallel(
        ParallelNode par,
        string scopePath,
        CompiledScopeNode? scopeNode,
        ref StepContext ctx)
    {
        int count = par.Children.Count;
        char[]? pooled = null;
        Span<char> statuses = count <= MaxStackallocChars
            ? stackalloc char[count]
            : (pooled = ArrayPool<char>.Shared.Rent(count)).AsSpan(0, count);

        try
        {
            statuses.Fill('r');
            ctx.SetCompositeProgress(scopePath, FormatParallelStatus(statuses));

            string[]? childPaths = scopeNode?.ChildScopePaths;
            for (int i = 0; i < count; i++)
            {
                BehaviorNode? child = ctx.Program.ResolveChild(par.Children[i]);
                if (child is null)
                {
                    statuses[i] = 'f';
                }
                else
                {
                    string childPath = childPaths is not null && (uint)i < (uint)childPaths.Length
                        ? childPaths[i]
                        : $"{scopePath}/{CompiledBehaviorProgram.FormatSmallInt(i)}";
                    ctx.Program.TryGetScopeNode(childPath, out CompiledScopeNode? childScope);
                    NodeOutcome outcome = EnterNode(child, childPath, childScope, ref ctx);
                    if (outcome == NodeOutcome.Halted)
                    {
                        return NodeOutcome.Halted;
                    }

                    statuses[i] = outcome switch
                    {
                        NodeOutcome.Succeed => 's',
                        NodeOutcome.Fail => 'f',
                        _ => 'r',
                    };
                }

                NodeOutcome? joined = EvaluateParallelJoin(par, statuses);
                if (joined is { } resolved)
                {
                    return FinalizeParallel(par, scopePath, resolved, ref ctx);
                }
            }

            ctx.SetCompositeProgress(scopePath, FormatParallelStatus(statuses));
            return NodeOutcome.Running;
        }
        finally
        {
            if (pooled is not null)
            {
                ArrayPool<char>.Shared.Return(pooled);
            }
        }
    }

    private static void PropagateOutcome(
        string childScopePath,
        CompiledScopeNode? childScopeNode,
        NodeOutcome outcome,
        ref StepContext ctx)
    {
        string currentPath = childScopePath;
        CompiledScopeNode? currentScope = childScopeNode;
        NodeOutcome currentOutcome = outcome;

        while (!ctx.BudgetExceeded)
        {
            if (currentScope is null)
            {
                ctx.Program.TryGetScopeNode(currentPath, out currentScope);
            }

            if (currentScope is not null
                ? !TryAdvanceFromKnownScope(ref currentPath, ref currentScope, ref currentOutcome, ref ctx)
                : !TryAdvanceFromDynamicScope(ref currentPath, ref currentScope, ref currentOutcome, ref ctx))
            {
                return;
            }
        }
    }

    private static bool TryAdvanceFromKnownScope(
        ref string currentPath,
        ref CompiledScopeNode? currentScope,
        ref NodeOutcome currentOutcome,
        ref StepContext ctx)
    {
        CompiledScopeNode known = currentScope!;
        if (known.UseParentScopePath is { } useParent)
        {
            currentPath = useParent;
            currentScope = null;
            return true;
        }

        if (known.ParentScopePath is not { } knownParent)
        {
            CompleteRun(ref ctx, currentOutcome == NodeOutcome.Succeed ? "done" : "failed", currentPath);
            return false;
        }

        ctx.Program.TryGetScopeNode(knownParent, out CompiledScopeNode? knownParentScope);
        BehaviorNode? knownParentNode = knownParentScope?.Node ?? ctx.Program.ResolveNodeAtScope(knownParent);
        if (knownParentNode is null)
        {
            CompleteRun(ref ctx, currentOutcome == NodeOutcome.Succeed ? "done" : "failed", knownParent);
            return false;
        }

        NodeOutcome next = AdvanceParent(knownParentNode, knownParent, knownParentScope, known.ChildIndexInParent, currentOutcome, ref ctx);
        if (next is NodeOutcome.Running or NodeOutcome.Halted)
        {
            return false;
        }

        currentPath = knownParent;
        currentScope = knownParentScope;
        currentOutcome = next;
        return true;
    }

    private static bool TryAdvanceFromDynamicScope(
        ref string currentPath,
        ref CompiledScopeNode? currentScope,
        ref NodeOutcome currentOutcome,
        ref StepContext ctx)
    {
        if (CompiledBehaviorProgram.TryStripUseSuffix(currentPath, out string usePath))
        {
            currentPath = usePath;
            return true;
        }

        if (!CompiledBehaviorProgram.TrySplitParentScope(currentPath, out string parentPath, out int childIndex))
        {
            CompleteRun(ref ctx, currentOutcome == NodeOutcome.Succeed ? "done" : "failed", currentPath);
            return false;
        }

        ctx.Program.TryGetScopeNode(parentPath, out CompiledScopeNode? parentScope);
        BehaviorNode? parent = parentScope?.Node ?? ctx.Program.ResolveNodeAtScope(parentPath);
        if (parent is null)
        {
            CompleteRun(ref ctx, currentOutcome == NodeOutcome.Succeed ? "done" : "failed", parentPath);
            return false;
        }

        NodeOutcome next = AdvanceParent(parent, parentPath, parentScope, childIndex, currentOutcome, ref ctx);
        if (next is NodeOutcome.Running or NodeOutcome.Halted)
        {
            return false;
        }

        currentPath = parentPath;
        currentScope = parentScope;
        currentOutcome = next;
        return true;
    }

    private static NodeOutcome AdvanceParent(
        BehaviorNode parent,
        string parentPath,
        CompiledScopeNode? parentScope,
        int childIndex,
        NodeOutcome childOutcome,
        ref StepContext ctx) => parent switch
        {
            SequenceNode seq => childOutcome == NodeOutcome.Succeed
                ? EnterSequence(seq, parentPath, parentScope, childIndex + 1, ref ctx)
                : FinishSequenceFail(seq, parentPath, ref ctx),
            FallbackNode fb => childOutcome == NodeOutcome.Fail
                ? EnterFallback(fb, parentPath, parentScope, childIndex + 1, ref ctx)
                : FinishFallbackSucceed(fb, parentPath, ref ctx),
            SelectNode sel => childOutcome == NodeOutcome.Succeed
                ? FinishSelectSucceed(parentPath, ref ctx)
                : EnterSelect(sel, parentPath, parentScope, childIndex + 1, ref ctx),
            ParallelNode par => AdvanceParallel(par, parentPath, childIndex, childOutcome, ref ctx),
            _ => childOutcome,
        };

    private static NodeOutcome FinishFallbackSucceed(FallbackNode fb, string scopePath, ref StepContext ctx)
    {
        ctx.RemoveCompositeProgress(scopePath);
        ResetNodeCountsAndOnce(fb, scopePath, ref ctx);
        return NodeOutcome.Succeed;
    }

    private static NodeOutcome FinishSelectSucceed(string scopePath, ref StepContext ctx)
    {
        ctx.RemoveCompositeProgress(scopePath);
        return NodeOutcome.Succeed;
    }

    private static NodeOutcome AdvanceParallel(
        ParallelNode par,
        string scopePath,
        int childIndex,
        NodeOutcome childOutcome,
        ref StepContext ctx)
    {
        int count = par.Children.Count;
        char[]? pooled = null;
        Span<char> statuses = count <= MaxStackallocChars
            ? stackalloc char[count]
            : (pooled = ArrayPool<char>.Shared.Rent(count)).AsSpan(0, count);

        try
        {
            ParseParallelStatus(ctx.GetCompositeProgressOrDefault(scopePath), statuses);
            if ((uint)childIndex < (uint)statuses.Length)
            {
                statuses[childIndex] = childOutcome == NodeOutcome.Succeed ? 's' : 'f';
            }

            NodeOutcome? joined = EvaluateParallelJoin(par, statuses);
            if (joined is { } resolved)
            {
                return FinalizeParallel(par, scopePath, resolved, ref ctx);
            }

            ctx.SetCompositeProgress(scopePath, FormatParallelStatus(statuses));
            return NodeOutcome.Running;
        }
        finally
        {
            if (pooled is not null)
            {
                ArrayPool<char>.Shared.Return(pooled);
            }
        }
    }

    private static NodeOutcome? EvaluateParallelJoin(ParallelNode par, ReadOnlySpan<char> statuses)
    {
        int succeeded = 0;
        int failed = 0;
        int running = 0;
        for (int i = 0; i < statuses.Length; i++)
        {
            if (statuses[i] == 's') { succeeded++; }
            else if (statuses[i] == 'f') { failed++; }
            else if (statuses[i] == 'r') { running++; }
        }

        return par.Join switch
        {
            ParallelJoinMode.All => failed > 0 ? NodeOutcome.Fail
                : succeeded == statuses.Length ? NodeOutcome.Succeed : null,
            ParallelJoinMode.Any => succeeded > 0 ? NodeOutcome.Succeed
                : failed == statuses.Length ? NodeOutcome.Fail : null,
            ParallelJoinMode.Quorum => succeeded >= par.Quorum ? NodeOutcome.Succeed
                : succeeded + running < par.Quorum ? NodeOutcome.Fail : null,
            _ => null,
        };
    }

    private static NodeOutcome FinalizeParallel(
        ParallelNode par,
        string scopePath,
        NodeOutcome outcome,
        ref StepContext ctx)
    {
        string cancelReason = outcome == NodeOutcome.Succeed
            ? "Parallel composite short-circuited on success."
            : "Parallel composite short-circuited on failure.";
        CancelParallelSiblings(scopePath, cancelReason, ref ctx);
        ctx.RemoveCompositeProgress(scopePath);
        ResetNodeCountsAndOnce(par, scopePath, ref ctx);

        if (outcome == NodeOutcome.Fail)
        {
            if (par.SpendOnFail is not null &&
                TrySpendCount(par.SpendOnFail, ref ctx, out NextTarget exhaustedTarget, out string? exhaustedReason))
            {
                ExecuteTarget(exhaustedTarget, scopePath, ref ctx, exhaustedReason);
                return NodeOutcome.Halted;
            }

            if (par.OnFail is { } onFail)
            {
                ExecuteTarget(onFail, scopePath, ref ctx, reason: null);
                return NodeOutcome.Halted;
            }
        }

        return outcome;
    }

    private static void CancelParallelSiblings(string parallelScopePath, string reason, ref StepContext ctx)
    {
        ReadOnlySpan<char> prefix = parallelScopePath.AsSpan();
        for (int i = ctx.ActiveLeafCount - 1; i >= 0; i--)
        {
            ActiveLeafCursor cursor = ctx.GetActiveLeaf(i);
            if (!IsChildScope(cursor.ScopePath.AsSpan(), prefix, '/'))
            {
                continue;
            }

            ctx.RemoveActiveLeafAt(i);
            if (cursor.IsAgentLeaf)
            {
                ctx.AddEffect(new CancelAgentEffect(cursor.LeafId, reason));
            }
        }

        IReadOnlyDictionary<string, string> progress = ctx.ReadCompositeProgress;
        if (progress.Count == 0)
        {
            return;
        }

        List<string>? staleKeys = null;
        foreach (string key in progress.Keys)
        {
            if (IsChildScope(key.AsSpan(), prefix, '/'))
            {
                staleKeys ??= [];
                staleKeys.Add(key);
            }
        }

        if (staleKeys is not null)
        {
            for (int i = 0; i < staleKeys.Count; i++)
            {
                ctx.RemoveCompositeProgress(staleKeys[i]);
            }
        }
    }

    private static void ParkRun(ref StepContext ctx, string reason)
    {
        ctx.ParkActiveLeaves();
        ctx.IsParked = true;
        string summary = FormatLeafSummary(ctx.ReadParkedLeaves);
        ctx.AddEffect(new ParkForHumanEffect(reason, summary));
    }

    private static void ResumeRun(ref StepContext ctx)
    {
        ctx.ResumeParkedLeaves();
        ctx.IsParked = false;
    }

    private static void CompleteRun(ref StepContext ctx, string outcome, string nodeId)
    {
        ctx.ClearAllLeaves();
        ctx.IsParked = false;
        ctx.IsCompleted = true;
        ctx.TerminalOutcome = outcome;
        ctx.AddEffect(new CompleteRunEffect(outcome, nodeId));
    }

    private static void EscalateRun(ref StepContext ctx, string reason, string nodeId)
    {
        ctx.ClearAllLeaves();
        ctx.IsParked = false;
        ctx.IsCompleted = true;
        ctx.TerminalOutcome = "escalated";
        ctx.AddEffect(new EscalateEffect(reason, nodeId));
    }

    private static void ResetNodeCountsAndOnce(BehaviorNode node, string scopePath, ref StepContext ctx)
    {
        if (node.Counts is not null)
        {
            foreach (KeyValuePair<string, BehaviorCountSpec> kv in node.Counts)
            {
                if (kv.Value.Scope == CountScope.Node)
                {
                    ctx.RemoveCount(kv.Key);
                }
            }
        }

        if (ctx.FiredOnceCount > 0)
        {
            ctx.RemoveFiredOnceWithPrefix(scopePath);
        }
    }

    private static void ResetExitedScope(
        ReadOnlySpan<char> lca,
        string originScope,
        string targetPath,
        ref StepContext ctx)
    {
        ctx.ClearActiveLeavesUnder(lca);
        string current = originScope;
        while (!current.AsSpan().SequenceEqual(lca) && current.Length > lca.Length)
        {
            ctx.Program.TryGetScopeNode(current, out CompiledScopeNode? scopeNode);
            BehaviorNode? node = scopeNode?.Node ?? ctx.Program.ResolveNodeAtScope(current);
            if (node is not null)
            {
                ResetNodeCountsAndOnce(node, current, ref ctx);
            }

            if (scopeNode?.UseParentScopePath is { } useParent)
            {
                current = useParent;
            }
            else if (scopeNode?.ParentScopePath is { } parentScope)
            {
                ctx.RemoveCompositeProgress(current);
                current = parentScope;
            }
            else if (CompiledBehaviorProgram.TryStripUseSuffix(current, out string usePath))
            {
                current = usePath;
            }
            else if (CompiledBehaviorProgram.TrySplitParentScope(current, out string parentPath, out _))
            {
                ctx.RemoveCompositeProgress(current);
                current = parentPath;
            }
            else
            {
                break;
            }
        }

        ctx.ClearActiveLeavesUnder(targetPath.AsSpan());
    }

    private static void SetAncestorCompositeProgress(
        string targetPath,
        CompiledScopeNode? targetScope,
        ref StepContext ctx)
    {
        string current = targetPath;
        CompiledScopeNode? currentScope = targetScope;
        while (true)
        {
            if (currentScope is not null && currentScope.ParentScopePath is { } knownParent)
            {
                ctx.SetCompositeProgress(knownParent, CompiledBehaviorProgram.FormatSmallInt(currentScope.ChildIndexInParent));
                current = knownParent;
                ctx.Program.TryGetScopeNode(current, out currentScope);
                continue;
            }

            if (!CompiledBehaviorProgram.TrySplitParentScope(current, out string parentPath, out int childIndex))
            {
                break;
            }

            ctx.SetCompositeProgress(parentPath, CompiledBehaviorProgram.FormatSmallInt(childIndex));
            current = parentPath;
            ctx.Program.TryGetScopeNode(current, out currentScope);
        }
    }

    private static ReadOnlySpan<char> FindLowestCommonAncestor(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int lastSegEnd = 0;
        for (int i = 0; i < len; i++)
        {
            char ca = a[i];
            if (ca != b[i])
            {
                return lastSegEnd == 0 ? "root" : a[..lastSegEnd];
            }

            if (ca == '/')
            {
                lastSegEnd = i;
            }
        }

        if (a.Length == b.Length)
        {
            return a;
        }

        if (a.Length > len && a[len] == '/')
        {
            return b;
        }

        if (b.Length > len && b[len] == '/')
        {
            return a;
        }

        return lastSegEnd == 0 ? "root" : a[..lastSegEnd];
    }

    private static bool IsChildScope(ReadOnlySpan<char> path, ReadOnlySpan<char> prefix, char separator) =>
        path.Length > prefix.Length &&
        path[prefix.Length] == separator &&
        path.StartsWith(prefix, StringComparison.Ordinal);

    private static string FormatLeafSummary(IReadOnlyList<ActiveLeafCursor> leaves)
    {
        int count = leaves.Count;
        if (count == 0)
        {
            return "idle";
        }

        if (count == 1)
        {
            return leaves[0].LeafId;
        }

        StringBuilder sb = new();
        sb.Append(leaves[0].LeafId);
        for (int i = 1; i < count; i++)
        {
            sb.Append(", ").Append(leaves[i].LeafId);
        }

        return sb.ToString();
    }

    private static IReadOnlyList<string> GetLegalCuesCompiled(CompiledBehaviorProgram program, BehaviorState state)
    {
        if (state.IsCompleted)
        {
            return [];
        }

        SortedSet<string> cues = new(StringComparer.Ordinal);
        CollectReflexCues(program, cues);

        if (!state.IsParked)
        {
            for (int i = 0; i < state.ActiveLeaves.Count; i++)
            {
                CollectLeafCues(program.ResolveNodeAtScope(state.ActiveLeaves[i].ScopePath), cues);
            }
        }

        return [.. cues];
    }

    private static void CollectReflexCues(CompiledBehaviorProgram program, SortedSet<string> cues)
    {
        for (int i = 0; i < BuiltInReflexCues.Length; i++)
        {
            cues.Add(BuiltInReflexCues[i]);
        }

        if (program.Definition.Root is not SelectNode rootSelect)
        {
            return;
        }

        for (int i = 0; i < rootSelect.Children.Count; i++)
        {
            BehaviorNode? child = program.ResolveChild(rootSelect.Children[i]);
            if (child is RuleNode rule)
            {
                AddCuePattern(rule.When, cues);
            }
            else if (child is not null && IsReflexSelect(child, program))
            {
                SelectNode sel = (SelectNode)child;
                for (int j = 0; j < sel.Children.Count; j++)
                {
                    if (program.ResolveChild(sel.Children[j]) is RuleNode inner)
                    {
                        AddCuePattern(inner.When, cues);
                    }
                }
            }
            else
            {
                break;
            }
        }
    }

    private static void CollectLeafCues(BehaviorNode? node, SortedSet<string> cues)
    {
        switch (node)
        {
            case AgentNode agent:
                cues.Add(agent.DoneCue);
                if (agent.FailCue is not null)
                {
                    cues.Add(agent.FailCue);
                }

                break;
            case GateNode gate:
                cues.Add(gate.PassCue);
                cues.Add(gate.FailCue);
                break;
            case AwaitNode awaitNode:
                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    AddCuePattern(awaitNode.Branches[i].When, cues);
                }

                break;
        }
    }

    private static ChoiceEvaluationResult EvaluateChoiceCompiled(
        CompiledBehaviorProgram program,
        BehaviorState currentState,
        BehaviorInput input)
    {
        IReadOnlyList<string> legalCues = GetLegalCuesCompiled(program, currentState);
        BehaviorStepResult<BehaviorState> step = StepCompiled(program, currentState, input);
        if (step.WasRejected)
        {
            return new ChoiceEvaluationResult(false, null, step.RejectionReason, legalCues);
        }

        BehaviorState next = step.NextState;
        string summary = next.IsCompleted
            ? $"completed:{next.TerminalOutcome}"
            : next.IsParked
                ? "parked"
                : next.ActiveLeaves.Count == 0
                    ? string.Empty
                    : FormatLeafSummary(next.ActiveLeaves);
        return new ChoiceEvaluationResult(true, summary, null, legalCues);
    }

    private static bool IsReflexSelect(BehaviorNode node, CompiledBehaviorProgram program)
    {
        if (node is not SelectNode select || select.Children.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < select.Children.Count; i++)
        {
            if (program.ResolveChild(select.Children[i]) is not RuleNode)
            {
                return false;
            }
        }

        return true;
    }

    private static void AddCuePattern(CuePattern pattern, SortedSet<string> cues)
    {
        int count = pattern.Count;
        for (int i = 0; i < count; i++)
        {
            cues.Add(pattern.GetAt(i));
        }
    }

    private static bool HasAllGates(
        IReadOnlySet<string> passedGates,
        IReadOnlyList<string>? required,
        out string? missing)
    {
        missing = null;
        if (required is null)
        {
            return true;
        }

        for (int i = 0; i < required.Count; i++)
        {
            if (!passedGates.Contains(required[i]))
            {
                missing = required[i];
                return false;
            }
        }

        return true;
    }

    private static string FormatParallelStatus(ReadOnlySpan<char> statuses)
    {
        if (statuses.Length == 0)
        {
            return "p:";
        }

        int totalLen = 2 + statuses.Length;
        char[]? pooled = null;
        Span<char> buffer = totalLen <= MaxStackallocChars
            ? stackalloc char[totalLen]
            : (pooled = ArrayPool<char>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

        try
        {
            buffer[0] = 'p';
            buffer[1] = ':';
            statuses.CopyTo(buffer[2..]);
            return new string(buffer);
        }
        finally
        {
            if (pooled is not null)
            {
                ArrayPool<char>.Shared.Return(pooled);
            }
        }
    }

    private static void ParseParallelStatus(string? raw, Span<char> destination)
    {
        destination.Fill('r');
        if (raw is null || !raw.StartsWith("p:", StringComparison.Ordinal))
        {
            return;
        }

        int copyLen = Math.Min(destination.Length, raw.Length - 2);
        raw.AsSpan(2, copyLen).CopyTo(destination);
    }

    private static BehaviorStepResult<BehaviorState> Reject(BehaviorState state, string reason, int stepsSpent) =>
        new(state, [], [], stepsSpent, WasRejected: true, RejectionReason: reason);

    private sealed class BehaviorFlow(CompiledBehaviorProgram program) : IBehaviorFlow
    {
        public string FlowId => program.Definition.Id;
        public string FlowVersion => program.Definition.Version;
        public string FlowHash => program.FlowHash;

        public (BehaviorState State, IReadOnlyList<BehaviorEffect> Effects) Start(
            decimal initialBudgetUsd = 0m,
            IReadOnlyDictionary<string, string>? initialVariables = null) =>
            StartCompiled(program, initialBudgetUsd, initialVariables);

        public BehaviorStepResult<BehaviorState> Step(BehaviorState currentState, BehaviorInput input)
        {
            ArgumentNullException.ThrowIfNull(currentState);
            ArgumentNullException.ThrowIfNull(input);
            return StepWithTap(program, currentState, input);
        }

        public IReadOnlyList<string> GetLegalCues(BehaviorState currentState) =>
            GetLegalCuesCompiled(program, currentState);

        public ChoiceEvaluationResult EvaluateChoice(BehaviorState currentState, BehaviorInput input) =>
            EvaluateChoiceCompiled(program, currentState, input);

        public string RenderBlueprint(Func<string, string?>? annotateAddress = null) =>
            BehaviorTreeRenderer.Render(program.Definition, annotateAddress);

        public string SerializeState(BehaviorState state) => BehaviorJsonSerializer.SerializeState(state);
        public BehaviorState DeserializeState(string json) => BehaviorJsonSerializer.DeserializeState(json);
        public string SerializeInput(BehaviorInput input) => BehaviorJsonSerializer.SerializeInput(input);
        public BehaviorInput DeserializeInput(string json) => BehaviorJsonSerializer.DeserializeInput(json);
    }

    private ref struct StepContext
    {
        public readonly CompiledBehaviorProgram Program;
        public readonly BehaviorInput Input;
        public readonly int MaxSteps;
        private readonly BehaviorState _seed;

        public int StepsSpent;
        public bool BudgetExceeded { get; private set; }

        public bool IsParked;
        public bool IsCompleted;
        public string? TerminalOutcome;
        public decimal RemainingBudgetUsd;
        public long LastUpdatedUnixMs;

        // Copy-on-Write mutable state containers (allocated only on first write).
        private List<ActiveLeafCursor>? _activeLeaves;
        private ActiveLeafCursor[]? _singleActiveLeafArray;
        private bool _activeLeavesEmpty;
        private bool _activeLeavesDirty;

        private List<ActiveLeafCursor>? _parkedLeaves;
        private bool _parkedLeavesEmpty;
        private bool _parkedLeavesDirty;

        private Dictionary<string, string>? _compositeProgress;
        private Dictionary<string, int>? _spentCounts;
        private HashSet<string>? _firedOnce;
        private HashSet<string>? _passedGates;
        private HashSet<string>? _presentArtifacts;
        private Dictionary<string, string>? _variables;

        // Inline 0/1/N accumulator for effects and fired addresses.
        private BehaviorEffect? _singleEffect;
        private BehaviorEffect[]? _singleEffectArray;
        private List<BehaviorEffect>? _multiEffects;

        private string? _singleAddress;
        private string[]? _singleAddressArray;
        private List<string>? _multiAddresses;

        public StepContext(CompiledBehaviorProgram program, BehaviorState seed, BehaviorInput input)
        {
            Program = program;
            Input = input;
            MaxSteps = program.Definition.Limits.MaxStepsPerTick;
            _seed = seed;
            IsParked = seed.IsParked;
            IsCompleted = seed.IsCompleted;
            TerminalOutcome = seed.TerminalOutcome;
            RemainingBudgetUsd = seed.RemainingBudgetUsd;
            LastUpdatedUnixMs = seed.LastUpdatedUnixMs;
        }

        public readonly int ActiveLeafCount =>
            _activeLeaves is not null ? _activeLeaves.Count
            : _singleActiveLeafArray is not null ? 1
            : _activeLeavesEmpty ? 0
            : _seed.ActiveLeaves.Count;

        public readonly ActiveLeafCursor GetActiveLeaf(int index) =>
            _activeLeaves is not null ? _activeLeaves[index]
            : _singleActiveLeafArray is not null ? _singleActiveLeafArray[index]
            : _seed.ActiveLeaves[index];

        public readonly IReadOnlyList<ActiveLeafCursor> ReadParkedLeaves =>
            _parkedLeaves is not null ? _parkedLeaves
            : _parkedLeavesEmpty ? []
            : _seed.ParkedLeaves;

        public readonly IReadOnlyDictionary<string, string> ReadCompositeProgress =>
            _compositeProgress ?? _seed.CompositeProgress;

        public readonly IReadOnlySet<string> ReadPassedGates =>
            _passedGates ?? _seed.PassedGates;

        public readonly int FiredOnceCount =>
            _firedOnce is not null ? _firedOnce.Count : _seed.FiredOnce.Count;

        public readonly GuardReadView BuildGuardReadView() =>
            new(
                RemainingBudgetUsd,
                _passedGates ?? _seed.PassedGates,
                _presentArtifacts ?? _seed.PresentArtifacts,
                _spentCounts ?? _seed.SpentCounts,
                _variables ?? _seed.Variables);

        public void ChargeStep()
        {
            StepsSpent++;
            if (StepsSpent > MaxSteps)
            {
                BudgetExceeded = true;
            }
        }

        public void MarkBudgetExceeded() => BudgetExceeded = true;

        public void RecordAddress(string address, string[]? cachedSingleArray = null)
        {
            if (_multiAddresses is not null)
            {
                _multiAddresses.Add(address);
                return;
            }

            if (_singleAddress is null && _singleAddressArray is null)
            {
                if (cachedSingleArray is not null)
                {
                    _singleAddressArray = cachedSingleArray;
                }
                else
                {
                    _singleAddress = address;
                }

                return;
            }

            string first = _singleAddress ?? _singleAddressArray![0];
            _singleAddress = null;
            _singleAddressArray = null;
            _multiAddresses = [first, address];
        }

        public void AddEffect(BehaviorEffect effect)
        {
            if (_multiEffects is not null)
            {
                _multiEffects.Add(effect);
                return;
            }

            if (_singleEffect is null && _singleEffectArray is null)
            {
                _singleEffect = effect;
                return;
            }

            _multiEffects = [];
            if (_singleEffect is not null)
            {
                _multiEffects.Add(_singleEffect);
                _singleEffect = null;
            }
            else if (_singleEffectArray is not null)
            {
                _multiEffects.AddRange(_singleEffectArray);
                _singleEffectArray = null;
            }

            _multiEffects.Add(effect);
        }

        public void AddCachedEffects(BehaviorEffect[] effects)
        {
            if (effects.Length == 0)
            {
                return;
            }

            if (_multiEffects is null && _singleEffect is null && _singleEffectArray is null)
            {
                _singleEffectArray = effects;
                return;
            }

            for (int i = 0; i < effects.Length; i++)
            {
                AddEffect(effects[i]);
            }
        }

        public void ApplyInputEnvelope(BehaviorInput evt)
        {
            if (evt.AddedArtifacts is not null)
            {
                for (int i = 0; i < evt.AddedArtifacts.Count; i++)
                {
                    AddArtifact(evt.AddedArtifacts[i]);
                }
            }

            if (evt.SetVariables is not null)
            {
                foreach (KeyValuePair<string, string> kv in evt.SetVariables)
                {
                    SetVariable(kv.Key, kv.Value);
                }
            }

            if (evt.CostSpentUsd is { } cost && cost > 0m)
            {
                RemainingBudgetUsd -= cost;
            }

            if (evt.AtUtc is { } atUtc)
            {
                LastUpdatedUnixMs = atUtc.ToUnixTimeMilliseconds();
            }
        }

        public readonly bool HasFiredOnce(string ruleKey) =>
            (_firedOnce ?? _seed.FiredOnce).Contains(ruleKey);

        public void AddFiredOnce(string ruleKey)
        {
            _firedOnce ??= new HashSet<string>(_seed.FiredOnce, StringComparer.Ordinal);
            _firedOnce.Add(ruleKey);
        }

        public void RemoveFiredOnceWithPrefix(string scopePath)
        {
            ReadOnlySpan<char> scope = scopePath.AsSpan();
            if (_firedOnce is null)
            {
                bool anyMatch = false;
                foreach (string key in _seed.FiredOnce)
                {
                    if (IsChildScope(key.AsSpan(), scope, '#'))
                    {
                        anyMatch = true;
                        break;
                    }
                }

                if (!anyMatch)
                {
                    return;
                }

                _firedOnce = new HashSet<string>(_seed.FiredOnce, StringComparer.Ordinal);
            }

            if (_firedOnce.Count == 0)
            {
                return;
            }

            string oncePrefix = $"{scopePath}#";
            _firedOnce.RemoveWhere(key => key.StartsWith(oncePrefix, StringComparison.Ordinal));
        }

        public void AddPassedGate(string gateName)
        {
            _passedGates ??= new HashSet<string>(_seed.PassedGates, StringComparer.Ordinal);
            _passedGates.Add(gateName);
        }

        public void ClearPassedGates()
        {
            if (_passedGates is not null)
            {
                _passedGates.Clear();
            }
            else if (_seed.PassedGates.Count > 0)
            {
                _passedGates = new HashSet<string>(StringComparer.Ordinal);
            }
        }

        public readonly bool HasArtifact(string artifact) =>
            (_presentArtifacts ?? _seed.PresentArtifacts).Contains(artifact);

        public void AddArtifact(string artifact)
        {
            _presentArtifacts ??= new HashSet<string>(_seed.PresentArtifacts, StringComparer.Ordinal);
            _presentArtifacts.Add(artifact);
        }

        public void SetVariable(string key, string value)
        {
            _variables ??= new Dictionary<string, string>(_seed.Variables, StringComparer.Ordinal);
            _variables[key] = value;
        }

        public int IncrementCount(string name)
        {
            _spentCounts ??= new Dictionary<string, int>(_seed.SpentCounts, StringComparer.Ordinal);
            int next = _spentCounts.TryGetValue(name, out int current) ? current + 1 : 1;
            _spentCounts[name] = next;
            return next;
        }

        public void RemoveCount(string name)
        {
            if (_spentCounts is not null)
            {
                _spentCounts.Remove(name);
            }
            else if (_seed.SpentCounts.ContainsKey(name))
            {
                _spentCounts = new Dictionary<string, int>(_seed.SpentCounts, StringComparer.Ordinal);
                _spentCounts.Remove(name);
            }
        }

        public readonly string? GetCompositeProgressOrDefault(string scopePath) =>
            ReadCompositeProgress.GetValueOrDefault(scopePath);

        public void SetCompositeProgress(string scopePath, string value)
        {
            _compositeProgress ??= new Dictionary<string, string>(_seed.CompositeProgress, StringComparer.Ordinal);
            _compositeProgress[scopePath] = value;
        }

        public void RemoveCompositeProgress(string scopePath)
        {
            if (_compositeProgress is not null)
            {
                _compositeProgress.Remove(scopePath);
            }
            else if (_seed.CompositeProgress.ContainsKey(scopePath))
            {
                _compositeProgress = new Dictionary<string, string>(_seed.CompositeProgress, StringComparer.Ordinal);
                _compositeProgress.Remove(scopePath);
            }
        }

        private List<ActiveLeafCursor> EnsureActiveLeavesList()
        {
            if (_activeLeaves is not null)
            {
                return _activeLeaves;
            }

            _activeLeavesDirty = true;
            if (_singleActiveLeafArray is not null)
            {
                _activeLeaves = [_singleActiveLeafArray[0]];
                _singleActiveLeafArray = null;
            }
            else if (_activeLeavesEmpty)
            {
                _activeLeaves = [];
                _activeLeavesEmpty = false;
            }
            else
            {
                _activeLeaves = [.. _seed.ActiveLeaves];
            }

            return _activeLeaves;
        }

        public void AddActiveLeaf(ActiveLeafCursor cursor, ActiveLeafCursor[]? cachedSingleArray)
        {
            if (_activeLeaves is null && _singleActiveLeafArray is null && (_activeLeavesEmpty || _seed.ActiveLeaves.Count == 0) && cachedSingleArray is not null)
            {
                _singleActiveLeafArray = cachedSingleArray;
                _activeLeavesEmpty = false;
                _activeLeavesDirty = true;
                return;
            }

            EnsureActiveLeavesList().Add(cursor);
        }

        public void RemoveActiveLeaf(ActiveLeafCursor cursor)
        {
            int count = ActiveLeafCount;
            if (count == 0)
            {
                return;
            }

            if (count == 1 && string.Equals(GetActiveLeaf(0).ScopePath, cursor.ScopePath, StringComparison.Ordinal))
            {
                _activeLeaves?.Clear();
                _singleActiveLeafArray = null;
                _activeLeavesEmpty = true;
                _activeLeavesDirty = true;
                return;
            }

            List<ActiveLeafCursor> list = EnsureActiveLeavesList();
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (string.Equals(list[i].ScopePath, cursor.ScopePath, StringComparison.Ordinal))
                {
                    list.RemoveAt(i);
                }
            }
        }

        public void RemoveActiveLeafAt(int index)
        {
            if (_singleActiveLeafArray is not null && index == 0)
            {
                _singleActiveLeafArray = null;
                _activeLeavesEmpty = true;
                _activeLeavesDirty = true;
                return;
            }

            EnsureActiveLeavesList().RemoveAt(index);
        }

        public void ClearActiveLeavesUnder(ReadOnlySpan<char> prefixScope)
        {
            int count = ActiveLeafCount;
            if (count == 0)
            {
                return;
            }

            for (int i = count - 1; i >= 0; i--)
            {
                ReadOnlySpan<char> path = GetActiveLeaf(i).ScopePath.AsSpan();
                if (path.SequenceEqual(prefixScope) ||
                    IsChildScope(path, prefixScope, '/') ||
                    IsChildScope(path, prefixScope, '~'))
                {
                    RemoveActiveLeafAt(i);
                }
            }
        }

        public void ParkActiveLeaves()
        {
            _parkedLeavesDirty = true;
            _activeLeavesDirty = true;

            int activeCount = ActiveLeafCount;
            if (activeCount == 0)
            {
                _parkedLeaves?.Clear();
                _parkedLeavesEmpty = true;
                return;
            }

            List<ActiveLeafCursor> parked = _parkedLeaves ??= [];
            parked.Clear();
            for (int i = 0; i < activeCount; i++)
            {
                parked.Add(GetActiveLeaf(i));
            }

            _parkedLeavesEmpty = false;
            _activeLeaves?.Clear();
            _singleActiveLeafArray = null;
            _activeLeavesEmpty = true;
        }

        public void ResumeParkedLeaves()
        {
            _activeLeavesDirty = true;
            _parkedLeavesDirty = true;

            IReadOnlyList<ActiveLeafCursor> parked = ReadParkedLeaves;
            if (parked.Count == 0)
            {
                _activeLeaves?.Clear();
                _singleActiveLeafArray = null;
                _activeLeavesEmpty = true;
                return;
            }

            List<ActiveLeafCursor> active = _activeLeaves ??= [];
            active.Clear();
            active.AddRange(parked);
            _singleActiveLeafArray = null;
            _activeLeavesEmpty = false;

            _parkedLeaves?.Clear();
            _parkedLeavesEmpty = true;
        }

        public void ClearAllLeaves()
        {
            if (ActiveLeafCount > 0)
            {
                _activeLeaves?.Clear();
                _singleActiveLeafArray = null;
                _activeLeavesEmpty = true;
                _activeLeavesDirty = true;
            }

            if (ReadParkedLeaves.Count > 0)
            {
                _parkedLeaves?.Clear();
                _parkedLeavesEmpty = true;
                _parkedLeavesDirty = true;
            }
        }

        public BehaviorState BuildState()
        {
            IReadOnlyList<ActiveLeafCursor> activeLeaves = !_activeLeavesDirty
                ? _seed.ActiveLeaves
                : _singleActiveLeafArray is not null
                    ? _singleActiveLeafArray
                    : _activeLeavesEmpty || (_activeLeaves is { Count: 0 })
                        ? []
                        : _activeLeaves!;

            IReadOnlyList<ActiveLeafCursor> parkedLeaves = !_parkedLeavesDirty
                ? _seed.ParkedLeaves
                : _parkedLeavesEmpty || (_parkedLeaves is { Count: 0 })
                    ? []
                    : _parkedLeaves!;

            bool hasChange =
                _activeLeavesDirty ||
                _parkedLeavesDirty ||
                IsParked != _seed.IsParked ||
                IsCompleted != _seed.IsCompleted ||
                !string.Equals(TerminalOutcome, _seed.TerminalOutcome, StringComparison.Ordinal) ||
                _compositeProgress is not null ||
                _spentCounts is not null ||
                _firedOnce is not null ||
                _passedGates is not null ||
                _presentArtifacts is not null ||
                _variables is not null ||
                RemainingBudgetUsd != _seed.RemainingBudgetUsd ||
                LastUpdatedUnixMs != _seed.LastUpdatedUnixMs ||
                !string.Equals(_seed.FlowId, Program.Definition.Id, StringComparison.Ordinal) ||
                !string.Equals(_seed.FlowVersion, Program.Definition.Version, StringComparison.Ordinal) ||
                !string.Equals(_seed.FlowHash, Program.FlowHash, StringComparison.Ordinal);

            if (!hasChange)
            {
                return _seed;
            }

            return new BehaviorState
            {
                ActiveLeaves = activeLeaves,
                ParkedLeaves = parkedLeaves,
                IsParked = IsParked,
                IsCompleted = IsCompleted,
                TerminalOutcome = TerminalOutcome,
                CompositeProgress = _compositeProgress ?? _seed.CompositeProgress,
                SpentCounts = _spentCounts ?? _seed.SpentCounts,
                FiredOnce = _firedOnce ?? _seed.FiredOnce,
                PassedGates = _passedGates ?? _seed.PassedGates,
                PresentArtifacts = _presentArtifacts ?? _seed.PresentArtifacts,
                Variables = _variables ?? _seed.Variables,
                RemainingBudgetUsd = RemainingBudgetUsd,
                LastUpdatedUnixMs = LastUpdatedUnixMs,
                FlowId = Program.Definition.Id,
                FlowVersion = Program.Definition.Version,
                FlowHash = Program.FlowHash,
            };
        }

        public BehaviorState BuildBudgetExceededState() => BuildState() with
        {
            ActiveLeaves = [],
            ParkedLeaves = [],
            IsParked = false,
            IsCompleted = true,
            TerminalOutcome = "escalated",
        };

        public readonly IReadOnlyList<BehaviorEffect> BuildEffects() =>
            _multiEffects is not null ? _multiEffects
            : _singleEffectArray is not null ? _singleEffectArray
            : _singleEffect is not null ? [_singleEffect]
            : [];

        public readonly IReadOnlyList<string> BuildFiredAddresses() =>
            _multiAddresses is not null ? _multiAddresses
            : _singleAddressArray is not null ? _singleAddressArray
            : _singleAddress is not null ? [_singleAddress]
            : [];

        public BehaviorStepResult<BehaviorState> BuildBudgetExceededResult() =>
            new(
                BuildBudgetExceededState(),
                [new EscalateEffect("Engine step budget exceeded.", "engine/budget")],
                BuildFiredAddresses(),
                StepsSpent);

        public BehaviorStepResult<BehaviorState> FinalizeResult(
            BehaviorState originalState,
            bool rejected,
            string? rejectionReason)
        {
            if (BudgetExceeded)
            {
                return BuildBudgetExceededResult();
            }

            return rejected
                ? Reject(originalState, rejectionReason ?? "Rejected.", StepsSpent)
                : new BehaviorStepResult<BehaviorState>(
                    BuildState(),
                    BuildEffects(),
                    BuildFiredAddresses(),
                    StepsSpent);
        }
    }
}

file static class DirectiveNodeExtensions
{
    public static bool TargetIsOutcomeOnly(this DirectiveNode node) =>
        !node.Then.IsNodeRef && node.Then.Directive is FlowDirective.Succeed or FlowDirective.Fail;
}
