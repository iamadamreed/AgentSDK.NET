namespace AgentSdk.Harness.Claude;

/// <summary>
/// Describes a matcher group of hook commands for a Claude lifecycle event.
/// </summary>
/// <param name="Matcher">Optional tool matcher pattern (for example <c>"*"</c> or <c>"Bash"</c>).</param>
/// <param name="Hooks">Ordered hook commands executed when the matcher matches.</param>
public sealed record ClaudeHookRule(string? Matcher, IReadOnlyList<ClaudeHookCommand> Hooks);
