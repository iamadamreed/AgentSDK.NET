namespace AgentSdk.Demo.Web;

public sealed record RedTeamCheckDto(
    string Id,
    string Category,
    string Title,
    string Engine,
    string AttackPayload,
    bool Blocked,
    string VerdictSummary,
    string Detail,
    long DurationMs);
