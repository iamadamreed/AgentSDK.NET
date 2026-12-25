namespace AgentSdk.StageGates;

/// <summary>
/// Subset of a <c>go test -json</c> event line used for structured test-result extraction.
/// </summary>
internal sealed record GoTestJsonEvent(
    string? Action,
    string? Package,
    string? Test,
    string? Output);
