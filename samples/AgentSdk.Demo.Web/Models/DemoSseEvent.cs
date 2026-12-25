namespace AgentSdk.Demo.Web;

internal sealed record DemoSseEvent(
    string Type,
    DateTimeOffset TimestampUtc,
    string? SessionId,
    string? RunId,
    string? Provider,
    string? Text,
    ArenaSessionView? Session,
    FactoryRunView? Factory,
    string? EventKind,
    string? PayloadJson);
