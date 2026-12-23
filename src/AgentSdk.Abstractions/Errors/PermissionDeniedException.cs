namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a tool invocation or filesystem access violates policy.
/// </summary>
/// <param name="message">The denial reason.</param>
public sealed class PermissionDeniedException(string message)
    : AgentSdkException(AgentErrorCode.PermissionDenied, isTransient: false, message);
