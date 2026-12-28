namespace AgentSdk.Harness.Claude;

/// <summary>
/// Typed configuration model for Claude Code <c>settings.json</c> staged via <c>--settings</c>.
/// </summary>
public sealed record ClaudeSettingsSpec
{
    /// <summary>Gets lifecycle hook rules keyed by Claude hook event name (for example <c>PreToolUse</c>).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ClaudeHookRule>> Hooks { get; init; }
        = new Dictionary<string, IReadOnlyList<ClaudeHookRule>>(StringComparer.Ordinal);

    /// <summary>Gets optional typed permission settings.</summary>
    public ClaudePermissionsSettings? Permissions { get; init; }

    /// <summary>Gets an optional flag disabling shell execution inside staged skills.</summary>
    public bool? DisableSkillShellExecution { get; init; }

    /// <summary>Gets an optional session retention period in days.</summary>
    public int? CleanupPeriodDays { get; init; }

    /// <summary>Gets an optional cross-session inbound message policy (<c>accept</c>, <c>hold</c>, or <c>refuse</c>).</summary>
    public string? CrossSessionInbound { get; init; }

    /// <summary>Gets optional raw JSON object properties merged on top of the typed settings.</summary>
    public string? AdditionalPropertiesJson { get; init; }
}
