namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Result returned from <see cref="IAgentClient.RunAsync"/>.
/// </summary>
/// <param name="Turn">The executed turn result.</param>
/// <param name="FinalSnapshot">The immutable session snapshot at completion.</param>
public sealed record AgentRunResult(TurnResult Turn, SessionSnapshot FinalSnapshot);
