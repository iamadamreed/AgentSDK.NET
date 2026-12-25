namespace AgentSdk.Demo.Web;

internal sealed record HostStatusDto(
    DateTimeOffset TimestampUtc,
    string GuardrailSummary,
    IReadOnlyList<ToolchainInfoDto> Toolchains,
    IReadOnlyList<ProviderReadinessDto> Providers,
    bool SandboxReady = false,
    string? SandboxSummary = null);
