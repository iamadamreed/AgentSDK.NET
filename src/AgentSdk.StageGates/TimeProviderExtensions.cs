namespace AgentSdk.StageGates;

/// <summary>
/// Shared <see cref="TimeProvider"/> helpers for stage gate latency measurement.
/// </summary>
internal static class TimeProviderExtensions
{
    public static long GetElapsedMs(this TimeProvider timeProvider, long startTimestamp) =>
        (long)timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
}
