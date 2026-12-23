namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Provider-agnostic model capability tier requested by an agent definition.
/// </summary>
public enum ModelTier
{
    /// <summary>Highest-capability reasoning model for architecture, security audits, and complex debugging.</summary>
    FrontierReasoning = 1,

    /// <summary>Balanced model for feature implementation, refactoring, and PR review.</summary>
    BalancedCoding = 2,

    /// <summary>Fast, low-cost model for triage, lookup, and lightweight checks.</summary>
    FastScout = 3,
}
