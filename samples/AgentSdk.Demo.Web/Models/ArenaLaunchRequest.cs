namespace AgentSdk.Demo.Web;

internal sealed record ArenaLaunchRequest(
    IReadOnlyList<string> Providers,
    string Prompt);
