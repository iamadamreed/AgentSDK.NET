using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Capabilities.Agents;

/// <summary>
/// Provider-agnostic model selection intent resolved at session launch time.
/// </summary>
/// <param name="Tier">The desired model capability tier.</param>
/// <param name="PreferredProvider">Optional preferred harness provider.</param>
/// <param name="ProviderModelOverrides">Optional explicit vendor model names keyed by provider.</param>
/// <param name="FallbackOrder">Optional ordered fallback provider list.</param>
/// <param name="Effort">Optional reasoning effort hint.</param>
public sealed record ModelIntent(
    ModelTier Tier,
    AgentProviderId? PreferredProvider = null,
    IReadOnlyDictionary<AgentProviderId, string>? ProviderModelOverrides = null,
    IReadOnlyList<AgentProviderId>? FallbackOrder = null,
    ReasoningEffort? Effort = null);
