using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.LiveProbes.Tests;

/// <summary>
/// Guardrail restricting live subscription compatibility smoke tests to approved
/// lowest-quota models executed at <see cref="ReasoningEffort.Low"/>.
/// </summary>
internal static class CheapestModelGuardrail
{
    private const ReasoningEffort RequiredEffort = ReasoningEffort.Low;

    private static readonly ProviderModelPolicy ClaudePolicy = new(
        DefaultModel: "haiku",
        AllowedModels: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "haiku",
            "claude-haiku-5-5",
            "claude-haiku-4-5",
        });

    private static readonly ProviderModelPolicy AntigravityPolicy = new(
        DefaultModel: "gemini-helium",
        AllowedModels: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "gemini-helium",
            "gemini-4-hydrogen",
        });

    private static readonly ProviderModelPolicy GrokPolicy = new(
        DefaultModel: "grok-4.5",
        AllowedModels: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "grok-4.5",
        });

    /// <summary>
    /// Returns the default approved lowest-quota model identifier for <paramref name="provider"/>.
    /// </summary>
    public static string GetDefaultModel(AgentProviderId provider) =>
        GetPolicy(provider).DefaultModel;

    /// <summary>
    /// Validates that <paramref name="model"/> and <paramref name="effort"/> match an approved
    /// lowest-quota target for <paramref name="provider"/>, throwing <see cref="InvalidOperationException"/> otherwise.
    /// </summary>
    public static void ValidateOrThrow(
        AgentProviderId provider,
        string? model,
        ReasoningEffort? effort)
    {
        ProviderModelPolicy policy = GetPolicy(provider);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(
                $"Live smoke test for provider '{provider}' requires an approved low-quota model.");
        }

        string trimmedModel = model.Trim();
        if (!policy.AllowedModels.Contains(trimmedModel))
        {
            string allowedList = string.Join(", ", policy.AllowedModels.Order(StringComparer.OrdinalIgnoreCase));
            throw new InvalidOperationException(
                $"Model '{trimmedModel}' is not approved for live smoke tests on provider '{provider}'. Allowed: [{allowedList}].");
        }

        if (effort != RequiredEffort)
        {
            throw new InvalidOperationException(
                $"Live smoke test for provider '{provider}' requires ReasoningEffort.{RequiredEffort}, but got '{effort?.ToString() ?? "null"}'.");
        }
    }

    private static ProviderModelPolicy GetPolicy(AgentProviderId provider)
    {
        if (provider == AgentProviderId.Claude)
        {
            return ClaudePolicy;
        }

        if (provider == AgentProviderId.Antigravity)
        {
            return AntigravityPolicy;
        }

        if (provider == AgentProviderId.Grok)
        {
            return GrokPolicy;
        }

        throw new InvalidOperationException(
            $"Provider '{provider}' does not have an approved live smoke test model policy.");
    }

    private sealed record ProviderModelPolicy(
        string DefaultModel,
        HashSet<string> AllowedModels);
}
