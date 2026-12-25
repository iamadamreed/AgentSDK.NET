namespace AgentSdk.Demo.Web;

internal sealed record FactoryGateVerdictDto(
    string GateName,
    string Status,
    string Summary,
    double DurationMs,
    int FindingCount);
