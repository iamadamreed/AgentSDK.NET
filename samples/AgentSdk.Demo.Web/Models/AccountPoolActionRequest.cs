namespace AgentSdk.Demo.Web;

/// <summary>
/// Request payload for triggering an action in the interactive Account Pool &amp; Failover Lab.
/// </summary>
/// <param name="Action">
/// Action identifier: <c>burst</c>, <c>pre_output_429</c>, <c>post_output_429</c>,
/// <c>refresh_race</c>, <c>advance_hour</c>, <c>toggle_pause</c>, or <c>reset</c>.
/// </param>
/// <param name="Provider">Optional target provider identifier (used by <c>toggle_pause</c>).</param>
/// <param name="AccountId">Optional target account identifier (used by <c>toggle_pause</c>).</param>
public sealed record AccountPoolActionRequest(
    string Action,
    string? Provider = null,
    string? AccountId = null);
