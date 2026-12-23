namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when an optional distributed fabric dependency cannot be reached.
/// </summary>
/// <param name="message">The failure message.</param>
/// <param name="inner">The optional underlying exception.</param>
public sealed class FabricUnavailableException(string message, Exception? inner = null)
    : AgentSdkException(AgentErrorCode.FabricUnavailable, isTransient: true, message, inner);
