namespace AgentSdk.StageGates;

/// <summary>
/// Defines thresholds and path patterns that trigger human approval in <see cref="HumanApprovalStageGate"/>.
/// </summary>
public sealed record RiskTriggerPolicy
{
    /// <summary>Gets the maximum allowed number of changed files before escalating to a human.</summary>
    public int MaxChangedFiles { get; init; } = 20;

    /// <summary>Gets the maximum allowed number of added or removed lines before escalating to a human.</summary>
    public int MaxChangedLines { get; init; } = 500;

    /// <summary>Gets glob patterns for high-risk paths that always trigger human review.</summary>
    public IReadOnlyList<string> RiskyPathGlobs { get; init; } =
    [
        ".github/workflows/**",
        "**/Dockerfile*",
        "**/*.csproj",
        "Directory.*.props",
        "**/Directory.*.props",
        "Directory.Packages.props",
        "**/Directory.Packages.props",
        "**/packages.lock.json",
        "**/package-lock.json",
        "**/pnpm-lock.yaml",
        "**/Cargo.lock",
        "**/go.sum",
        "**/poetry.lock",
        "**/uv.lock",
        "**/.gitattributes",
        "migrations/**",
        "**/migrations/**",
        "auth/**",
        "**/auth/**",
        "security/**",
        "**/security/**",
        "secrets/**",
        "**/secrets/**",
        "**/*.pem",
        "**/*.key",
        "**/.env*",
    ];

    /// <summary>Gets the undo window duration used when running in <see cref="HumanApprovalMode.UndoWindow"/> mode.</summary>
    public TimeSpan UndoWindowDuration { get; init; } = TimeSpan.FromSeconds(60);
}
