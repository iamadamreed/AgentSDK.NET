namespace AgentSdk.Harness.Claude;

/// <summary>
/// Configuration options for <see cref="ClaudeHarnessDriver"/>.
/// </summary>
public sealed record ClaudeHarnessDriverOptions
{
    /// <summary>Gets an optional explicit path or command name overriding <c>claude</c> lookup.</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Gets optional default Claude settings staged at launch and merged with per-session overrides.</summary>
    public ClaudeSettingsSpec? DefaultSettings { get; init; }

    /// <summary>Gets a value indicating whether <c>--include-hook-events</c> is passed to the Claude CLI.</summary>
    public bool IncludeHookEvents { get; init; }

    /// <summary>Gets a value indicating whether <c>--forward-subagent-text</c> is passed to the Claude CLI.</summary>
    public bool ForwardSubagentText { get; init; }
}
