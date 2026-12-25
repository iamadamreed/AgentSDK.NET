namespace AgentSdk.Demo.Web;

internal sealed record FactoryTimelineEntry(
    DateTimeOffset TimestampUtc,
    string Stage,
    string EventName,
    string Message,
    string? Provider);
