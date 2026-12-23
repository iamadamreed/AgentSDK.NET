using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a harness CLI executable cannot be resolved on the host.
/// </summary>
/// <param name="provider">The harness provider identifier.</param>
/// <param name="executablePath">The expected executable name or path.</param>
public sealed class CliNotFoundException(AgentProviderId provider, string executablePath)
    : AgentSdkException(
        AgentErrorCode.CliNotFound,
        isTransient: false,
        $"CLI for '{provider}' not found at '{executablePath}'.")
{
    /// <summary>Gets the provider identifier whose CLI was missing.</summary>
    public AgentProviderId Provider { get; } = provider;

    /// <summary>Gets the unresolved executable name or path.</summary>
    public string ExecutablePath { get; } = executablePath;
}
