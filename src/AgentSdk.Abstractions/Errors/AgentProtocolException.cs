namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when malformed or unexpected frames are received from a harness wire stream.
/// </summary>
/// <param name="message">The protocol violation message.</param>
/// <param name="inner">The optional underlying exception.</param>
public sealed class AgentProtocolException(string message, Exception? inner = null)
    : AgentSdkException(AgentErrorCode.ProtocolError, isTransient: false, message, inner);
