namespace AgentSdk.Harness.Claude;

/// <summary>
/// Describes a single shell command hook entry in Claude <c>settings.json</c>.
/// </summary>
/// <param name="Command">Command executed by Claude Code when the hook fires.</param>
/// <param name="TimeoutSeconds">Optional per-hook timeout in seconds. Must be positive when specified.</param>
/// <param name="OnFailure">Optional failure policy (for example <c>"block"</c> so timed-out command hooks fail closed).</param>
public sealed record ClaudeHookCommand(string Command, int? TimeoutSeconds = null, string? OnFailure = null);
