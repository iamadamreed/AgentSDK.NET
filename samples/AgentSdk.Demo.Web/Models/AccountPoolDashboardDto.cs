namespace AgentSdk.Demo.Web;

/// <summary>
/// Aggregate dashboard snapshot for the interactive Account Pool &amp; Failover Lab.
/// </summary>
/// <param name="SimulatedNowUtc">Current simulated UTC clock timestamp driving cooldowns and quota resets.</param>
/// <param name="SoftThresholdPct">Soft utilization threshold percentage above which slots are deferred.</param>
/// <param name="SelectionCount">Cumulative count of pool acquisitions recorded in this lab session.</param>
/// <param name="FailoverCount">Cumulative count of transparent pre-output failovers executed.</param>
/// <param name="Accounts">Ordered list of provider account slots.</param>
/// <param name="ActionLog">Recent chronological lab event log entries.</param>
public sealed record AccountPoolDashboardDto(
    DateTimeOffset SimulatedNowUtc,
    double SoftThresholdPct,
    int SelectionCount,
    int FailoverCount,
    IReadOnlyList<AccountSlotViewDto> Accounts,
    IReadOnlyList<string> ActionLog);
