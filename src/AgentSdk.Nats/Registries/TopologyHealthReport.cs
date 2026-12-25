namespace AgentSdk.Nats.Registries;

/// <summary>
/// Result of validating JetStream mirror/source replication health or durable NATS server configuration guardrails.
/// </summary>
/// <param name="Target">Stream name or configuration file identifier that was evaluated.</param>
/// <param name="IsHealthy">Whether every evaluated check passed with zero violations.</param>
/// <param name="Issues">Ordered list of human-readable violation descriptions (empty when healthy).</param>
/// <param name="CheckedSources">Number of mirror and source links evaluated (0 for config-only checks).</param>
/// <param name="MaxObservedLag">Highest message lag observed across evaluated mirror and source links.</param>
public sealed record TopologyHealthReport(
    string Target,
    bool IsHealthy,
    IReadOnlyList<string> Issues,
    int CheckedSources = 0,
    long MaxObservedLag = 0)
{
    /// <summary>Creates a healthy report for <paramref name="target"/>.</summary>
    /// <param name="target">Evaluated stream or configuration target name.</param>
    /// <param name="checkedSources">Number of mirror and source links evaluated.</param>
    /// <param name="maxObservedLag">Highest message lag observed across healthy links.</param>
    public static TopologyHealthReport Healthy(string target, int checkedSources = 0, long maxObservedLag = 0) =>
        new(target, IsHealthy: true, [], checkedSources, maxObservedLag);

    /// <summary>Creates an unhealthy report containing <paramref name="issues"/>.</summary>
    /// <param name="target">Evaluated stream or configuration target name.</param>
    /// <param name="issues">Violation descriptions explaining why validation failed.</param>
    /// <param name="checkedSources">Number of mirror and source links evaluated.</param>
    /// <param name="maxObservedLag">Highest message lag observed across evaluated links.</param>
    public static TopologyHealthReport Unhealthy(
        string target,
        IReadOnlyList<string> issues,
        int checkedSources = 0,
        long maxObservedLag = 0)
    {
        ArgumentNullException.ThrowIfNull(issues);
        return new TopologyHealthReport(target, issues.Count == 0, [.. issues], checkedSources, maxObservedLag);
    }
}
