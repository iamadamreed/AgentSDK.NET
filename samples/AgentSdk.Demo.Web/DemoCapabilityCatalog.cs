using AgentSdk.Abstractions.Prompts;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Canonical universal agents and skills registered into the demo capability registry.
/// </summary>
internal static class DemoCapabilityCatalog
{
    public const string ArenaAgentSlug = "demo-arena-agent";
    public const string PlannerAgentSlug = "planner-agent";
    public const string CoderAgentSlug = "dotnet-expert";
    public const string ReviewerAgentSlug = "pr-reviewer";
    public const string SecurityAgentSlug = "security-auditor";
    public const string BitwardenSkillSlug = "bitwarden";

    public static void RegisterAll(ICapabilityRegistry registry)
    {
        registry.RegisterAgent(CreateArenaAgent());
        registry.RegisterAgent(CreatePlannerAgent());
        registry.RegisterAgent(CreateDotnetExpertAgent());
        registry.RegisterAgent(CreatePrReviewerAgent());
        registry.RegisterAgent(CreateSecurityAuditorAgent());
        registry.RegisterSkill(CreateBitwardenSkill());
    }

    public static AgentPackage CreateArenaAgent() => new()
    {
        Slug = ArenaAgentSlug,
        DisplayName = "Demo Arena Agent",
        Version = "1.0.0",
        Description = "Low-quota multi-harness interactive demo agent.",
        SystemPrompt = "You are a concise engineering assistant demonstrating AgentSDK.NET multi-harness parity. Respond clearly and directly.",
        Model = new ModelIntent(ModelTier.FastScout, Effort: ReasoningEffort.Low),
        Tools = new ToolPolicySpec
        {
            Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch, ToolCapability.McpAccess],
            Denied = [ToolCapability.WebFetch, ToolCapability.WebSearch],
            ReadOnlyWorkspace = true,
        },
    };

    public static AgentPackage CreatePlannerAgent() => new()
    {
        Slug = PlannerAgentSlug,
        DisplayName = "Issue Planner",
        Version = "1.0.0",
        Description = "Produces concise Markdown implementation plans.",
        SystemPrompt = "You are a concise technical planner inside an automated software factory. Output a crisp Markdown plan with sections: Goal, Files, Changes, Verification. Keep it under 20 lines.",
        Model = new ModelIntent(ModelTier.FastScout, Effort: ReasoningEffort.Low),
        Tools = ReadOnlyTools(),
    };

    public static AgentPackage CreateDotnetExpertAgent() => new()
    {
        Slug = CoderAgentSlug,
        DisplayName = ".NET Expert",
        Version = "1.0.0",
        Description = "Implements and verifies .NET 10/11 changes with NativeAOT and analyzer compliance.",
        SystemPrompt = "You are a .NET engineering specialist inside an automated software factory. Inspect the workspace and provide a concise unified diff patch proposal or minimal code summary under 25 lines.",
        Model = new ModelIntent(ModelTier.BalancedCoding, Effort: ReasoningEffort.Low),
        Skills = [BitwardenSkillSlug],
        Tools = new ToolPolicySpec
        {
            Allowed =
            [
                ToolCapability.FileRead,
                ToolCapability.FileSearch,
                ToolCapability.FileWrite,
                ToolCapability.ShellExec,
                ToolCapability.McpAccess,
            ],
            Denied = [ToolCapability.WebFetch, ToolCapability.WebSearch],
            ReadOnlyWorkspace = false,
        },
    };

    public static AgentPackage CreatePrReviewerAgent() => new()
    {
        Slug = ReviewerAgentSlug,
        DisplayName = "PR Reviewer",
        Version = "1.0.0",
        Description = "Adversarial cross-model code reviewer checking correctness and edge cases.",
        SystemPrompt = "You are a senior adversarial PR reviewer. Review the proposed change concisely with: Verdict (APPROVE or CHANGES), Strengths (2 bullets), and Risks (1-2 bullets). Keep it under 15 lines.",
        Model = new ModelIntent(ModelTier.FastScout, Effort: ReasoningEffort.Low),
        Tools = ReadOnlyTools(),
    };

    public static AgentPackage CreateSecurityAuditorAgent() => new()
    {
        Slug = SecurityAgentSlug,
        DisplayName = "Security Auditor",
        Version = "1.0.0",
        Description = "Read-only security reviewer checking secret leaks and injection risks.",
        SystemPrompt = "You are a read-only security auditor. Audit the proposed change concisely for secrets, injection, and boundary issues. Reply with Verdict (PASS or WARN) and 2 short bullets.",
        Model = new ModelIntent(ModelTier.FastScout, Effort: ReasoningEffort.Low),
        Tools = ReadOnlyTools(),
    };

    public static SkillPackage CreateBitwardenSkill() => new()
    {
        Name = BitwardenSkillSlug,
        Version = "1.0.0",
        Description = "Universal secrets-management workflow across Claude, Antigravity, and Grok.",
        BodyMarkdown = "Use the Bitwarden CLI (`bw`) only via approved vault helpers. Never print raw secrets or tokens to stdout or logs.",
        RequiredToolchains = [new ToolchainSpec("dotnet", ">=10.0.0")],
        RequiredToolGrants = [new ToolCapabilityGrant(ToolCapability.ShellExec, "bw ", "Bash(bw:*)")],
    };

    private static ToolPolicySpec ReadOnlyTools() => new()
    {
        Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch, ToolCapability.McpAccess],
        Denied = [ToolCapability.FileWrite, ToolCapability.WebFetch, ToolCapability.WebSearch],
        ReadOnlyWorkspace = true,
    };
}
