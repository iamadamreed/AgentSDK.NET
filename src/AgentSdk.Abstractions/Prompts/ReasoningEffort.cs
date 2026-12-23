namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Canonical reasoning effort levels mapped to provider-specific flags where supported.
/// </summary>
public enum ReasoningEffort
{
    /// <summary>Low reasoning budget for fast responses.</summary>
    Low = 1,
    /// <summary>Balanced default reasoning budget.</summary>
    Medium = 2,
    /// <summary>High reasoning budget for complex tasks.</summary>
    High = 3,
    /// <summary>Maximum available reasoning budget.</summary>
    ExtraHigh = 4,
}
