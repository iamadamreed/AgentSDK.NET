namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Base exception type for all errors surfaced by AgentSDK.NET.
/// </summary>
/// <remarks>
/// Callers can inspect <see cref="Code"/> for structured categorization and <see cref="IsTransient"/> to distinguish
/// retryable infrastructure or quota failures from terminal configuration or policy errors.
/// </remarks>
/// <param name="code">The structured error code.</param>
/// <param name="isTransient">Whether retrying the operation may succeed.</param>
/// <param name="message">The human-readable error message.</param>
/// <param name="innerException">The optional underlying cause.</param>
public class AgentSdkException(
    AgentErrorCode code,
    bool isTransient,
    string message,
    Exception? innerException = null) : Exception(message, innerException)
{
    /// <summary>
    /// Gets the structured error code.
    /// </summary>
    public AgentErrorCode Code { get; } = code;

    /// <summary>
    /// Gets a value indicating whether the failure is transient and retryable.
    /// </summary>
    public bool IsTransient { get; } = isTransient;
}
