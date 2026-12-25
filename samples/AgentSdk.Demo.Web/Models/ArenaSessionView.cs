namespace AgentSdk.Demo.Web;

internal sealed record ArenaSessionView(
    string SessionId,
    string Provider,
    string Model,
    string Effort,
    string State,
    string? ParentSessionId,
    int Depth,
    int TurnCount,
    long InputTokens,
    long OutputTokens,
    long CachedReadTokens,
    double LastTurnMs,
    string Transcript,
    string? StatusNote,
    bool SupportsFork,
    bool IsBusy);
