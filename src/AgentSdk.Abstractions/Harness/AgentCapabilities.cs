namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Declares static or handshake-negotiated capabilities supported by a harness provider.
/// </summary>
/// <param name="SupportsResume">Whether existing sessions can be resumed after sleep.</param>
/// <param name="SupportsFork">Whether sessions can be forked preserving cached prefix context.</param>
/// <param name="SupportsStructuredOutput">Whether native JSON schema output enforcement is supported.</param>
/// <param name="SupportsImages">Whether image content blocks are accepted.</param>
/// <param name="SupportsAudio">Whether audio content blocks are accepted.</param>
/// <param name="SupportsReasoningEffort">Whether reasoning effort tuning is supported.</param>
/// <param name="SupportsHttpMcp">Whether Streamable HTTP MCP attachment is supported.</param>
/// <param name="SupportsStdioMcp">Whether stdio MCP attachment is supported.</param>
/// <param name="SupportsWarmMultiTurn">Whether a process stays warm across multiple turns.</param>
public sealed record AgentCapabilities(
    bool SupportsResume,
    bool SupportsFork,
    bool SupportsStructuredOutput,
    bool SupportsImages,
    bool SupportsAudio,
    bool SupportsReasoningEffort,
    bool SupportsHttpMcp,
    bool SupportsStdioMcp,
    bool SupportsWarmMultiTurn)
{
    /// <summary>Gets a value indicating whether multiple OAuth accounts can run concurrently without contention.</summary>
    public bool SupportsConcurrentOAuthAccounts { get; init; } = true;

    /// <summary>Gets a value indicating whether MCP tool results carrying image content blocks are delivered as native vision input.</summary>
    public bool SupportsMcpImageResults { get; init; } = true;

    /// <summary>Gets a value indicating whether launch-time CLI turn caps (<see cref="HarnessStartSpec.MaxTurns"/>) are enforced.</summary>
    public bool SupportsCliTurnLimit { get; init; }

    /// <summary>Gets a value indicating whether launch-time CLI USD budget caps (<see cref="HarnessStartSpec.MaxBudgetUsd"/>) are enforced.</summary>
    public bool SupportsCliBudgetLimit { get; init; }

    /// <summary>Gets a value indicating whether an explicit built-in tool schema list (<see cref="HarnessStartSpec.ExplicitToolSet"/>) is enforced.</summary>
    public bool SupportsExplicitToolSet { get; init; }

    /// <summary>Gets a value indicating whether a fallback model (<see cref="HarnessStartSpec.FallbackModel"/>) is supported.</summary>
    public bool SupportsFallbackModel { get; init; }

    /// <summary>Gets a value indicating whether provider-specific settings JSON (<see cref="HarnessStartSpec.ProviderSettingsJson"/>) is supported.</summary>
    public bool SupportsProviderSettings { get; init; }
}
