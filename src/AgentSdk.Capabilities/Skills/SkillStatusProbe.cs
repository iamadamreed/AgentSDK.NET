namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Declarative status probe replacing vendor-specific inline command preprocessors in skills.
/// </summary>
/// <param name="Name">Stable identifier for the status probe.</param>
/// <param name="Executable">Executable name or resolved command to run.</param>
/// <param name="Args">Command-line arguments passed to the executable.</param>
public sealed record SkillStatusProbe(
    string Name,
    string Executable,
    IReadOnlyList<string> Args);
