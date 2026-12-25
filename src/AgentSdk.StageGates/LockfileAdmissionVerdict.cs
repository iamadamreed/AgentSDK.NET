namespace AgentSdk.StageGates;

/// <summary>
/// Represents the deterministic admission verdict produced by <see cref="LockfileAdmissionStageGate"/>
/// for a single <see cref="LockfilePackageEntry"/>.
/// </summary>
/// <param name="Entry">The evaluated lockfile package entry.</param>
/// <param name="Decision">The admission decision (<see cref="Allow"/>, <see cref="Review"/>, <see cref="Hold"/>, or <see cref="Deny"/>).</param>
/// <param name="Reasons">Deterministic machine-readable reasons explaining the decision.</param>
/// <param name="RoutedRegistry">Optional private-scope mirror registry selected for this package.</param>
public sealed record LockfileAdmissionVerdict(
    LockfilePackageEntry Entry,
    string Decision,
    IReadOnlyList<string> Reasons,
    string? RoutedRegistry = null)
{
    /// <summary>Package passed all deterministic admission policies.</summary>
    public const string Allow = "ALLOW";

    /// <summary>Package requires human or policy review before merge.</summary>
    public const string Review = "REVIEW";

    /// <summary>Package is too newly published and must be held in quarantine.</summary>
    public const string Hold = "HOLD";

    /// <summary>Package violates a hard admission invariant and is denied fail-closed.</summary>
    public const string Deny = "DENY";

    /// <summary>Gets a value indicating whether <see cref="Decision"/> equals <see cref="Allow"/>.</summary>
    public bool IsAllowed => string.Equals(Decision, Allow, StringComparison.Ordinal);

    /// <summary>Gets a value indicating whether <see cref="Decision"/> equals <see cref="Deny"/>.</summary>
    public bool IsDenied => string.Equals(Decision, Deny, StringComparison.Ordinal);
}
