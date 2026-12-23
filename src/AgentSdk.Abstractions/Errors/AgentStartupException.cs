namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a harness process fails startup validation or handshake checks.
/// </summary>
/// <param name="message">The failure description.</param>
/// <param name="inner">The optional underlying exception.</param>
public sealed class AgentStartupException(string message, Exception? inner = null)
    : AgentSdkException(AgentErrorCode.StartupVerificationFailed, isTransient: false, message, inner);
