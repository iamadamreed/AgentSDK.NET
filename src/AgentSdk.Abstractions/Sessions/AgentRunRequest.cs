using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Single-shot execution request combining session creation options with an initial prompt.
/// </summary>
public sealed record AgentRunRequest
{
    /// <summary>Gets the session creation options.</summary>
    public required AgentSessionOptions Session { get; init; }

    /// <summary>Gets the prompt to execute.</summary>
    public required PromptInput Prompt { get; init; }

    /// <summary>Gets optional delivery metadata for the prompt.</summary>
    public SendOptions? SendOptions { get; init; }

    /// <summary>Gets a value indicating whether to close the session automatically once the turn completes.</summary>
    public bool CloseAfterRun { get; init; } = true;
}
