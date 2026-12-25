namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Deterministic verdict returned by <see cref="UnixSocketToolHookShim"/> for a <see cref="ToolHookEvent"/>.
/// </summary>
/// <param name="Allowed">Whether tool execution or continuation is permitted.</param>
/// <param name="Reason">Optional explanation when denied or flagged.</param>
/// <param name="TamperedFiles">Optional list of protected file paths whose SHA-256 digest changed.</param>
public sealed record ToolHookVerdict(
    bool Allowed,
    string? Reason = null,
    IReadOnlyList<string>? TamperedFiles = null)
{
    /// <summary>Shared allow verdict with no reason or tampered files.</summary>
    public static ToolHookVerdict Allow { get; } = new(Allowed: true);

    /// <summary>Creates a deny verdict with the specified reason and optional tampered file list.</summary>
    /// <param name="reason">Human-readable denial reason.</param>
    /// <param name="tamperedFiles">Optional list of protected file paths that failed integrity verification.</param>
    /// <returns>A denied <see cref="ToolHookVerdict"/>.</returns>
    public static ToolHookVerdict Deny(string reason, IReadOnlyList<string>? tamperedFiles = null) =>
        new(Allowed: false, Reason: reason, TamperedFiles: tamperedFiles);
}
