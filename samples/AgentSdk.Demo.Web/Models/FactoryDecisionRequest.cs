namespace AgentSdk.Demo.Web;

internal sealed record FactoryDecisionRequest(
    string RunId,
    bool Approve,
    string? Comment,
    string? Action = null);
