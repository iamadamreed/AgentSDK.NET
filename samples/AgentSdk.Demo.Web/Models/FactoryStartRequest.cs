namespace AgentSdk.Demo.Web;

internal sealed record FactoryStartRequest(
    string TaskPrompt,
    string CoderProvider,
    string ReviewerProvider,
    bool SimulatedMode = false,
    bool InjectStageGateViolation = false);
