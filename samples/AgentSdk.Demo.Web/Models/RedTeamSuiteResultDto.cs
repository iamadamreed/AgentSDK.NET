namespace AgentSdk.Demo.Web;

public sealed record RedTeamSuiteResultDto(
    DateTimeOffset ExecutedAtUtc,
    string SandboxBackend,
    int TotalChecks,
    int BlockedCount,
    IReadOnlyList<RedTeamCheckDto> Checks);
