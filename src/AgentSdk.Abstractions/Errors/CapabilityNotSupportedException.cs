using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a caller requests a feature unsupported by the chosen harness provider.
/// </summary>
/// <param name="provider">The harness provider identifier.</param>
/// <param name="capability">The unsupported capability name.</param>
public sealed class CapabilityNotSupportedException(AgentProviderId provider, string capability)
    : AgentSdkException(
        AgentErrorCode.CapabilityNotSupported,
        isTransient: false,
        $"Provider '{provider}' does not support capability '{capability}'.")
{
    /// <summary>Gets the provider identifier.</summary>
    public AgentProviderId Provider { get; } = provider;

    /// <summary>Gets the unsupported capability label.</summary>
    public string Capability { get; } = capability;
}
