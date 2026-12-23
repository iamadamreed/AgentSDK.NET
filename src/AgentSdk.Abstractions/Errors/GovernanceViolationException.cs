namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a cross-agent message or subagent spawn violates governance limits.
/// </summary>
/// <param name="message">The violation reason.</param>
public sealed class GovernanceViolationException(string message)
    : AgentSdkException(AgentErrorCode.GovernanceViolation, isTransient: false, message);
