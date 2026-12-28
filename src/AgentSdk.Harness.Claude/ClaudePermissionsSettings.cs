namespace AgentSdk.Harness.Claude;

/// <summary>
/// Typed permission settings serialized under the <c>permissions</c> object in Claude <c>settings.json</c>.
/// </summary>
/// <param name="BlockWritesOutsideWorkingDirectories">Optional flag blocking file writes outside working directories.</param>
/// <param name="Allow">Optional explicit allow rules.</param>
/// <param name="Deny">Optional explicit deny rules.</param>
public sealed record ClaudePermissionsSettings(
    bool? BlockWritesOutsideWorkingDirectories = null,
    IReadOnlyList<string>? Allow = null,
    IReadOnlyList<string>? Deny = null);
