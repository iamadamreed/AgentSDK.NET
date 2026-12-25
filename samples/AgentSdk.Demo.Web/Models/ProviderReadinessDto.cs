namespace AgentSdk.Demo.Web;

internal sealed record ProviderReadinessDto(
    string Provider,
    string DisplayName,
    string Model,
    string Effort,
    bool CliFound,
    bool AuthPresent,
    bool Ready,
    string? Note);
