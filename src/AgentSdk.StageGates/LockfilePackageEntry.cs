namespace AgentSdk.StageGates;

/// <summary>
/// Represents a single dependency entry parsed from a lockfile or supplied directly
/// to <see cref="LockfileAdmissionStageGate"/> for deterministic admission classification.
/// </summary>
public sealed record LockfilePackageEntry
{
    /// <summary>Gets the package identifier or module path.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the declared or resolved package version, if present.</summary>
    public string? Version { get; init; }

    /// <summary>Gets the package ecosystem token (for example <c>"nuget"</c>, <c>"npm"</c>, <c>"pnpm"</c>, <c>"cargo"</c>, <c>"go"</c>, or <c>"python"</c>).</summary>
    public string Ecosystem { get; init; } = "unknown";

    /// <summary>Gets the optional lockfile path where this entry originated.</summary>
    public string? LockfilePath { get; init; }

    /// <summary>Gets the optional integrity hash or checksum (for example <c>sha512-...</c> or <c>h1:...</c>).</summary>
    public string? Integrity { get; init; }

    /// <summary>Gets a value indicating whether an integrity hash was removed relative to the prior lockfile revision.</summary>
    public bool IntegrityRemoved { get; init; }

    /// <summary>Gets the optional resolved tarball, VCS, or registry URL.</summary>
    public string? ResolvedUrl { get; init; }

    /// <summary>Gets the optional source registry URL or name.</summary>
    public string? Registry { get; init; }

    /// <summary>Gets the optional UTC timestamp when this package version was published.</summary>
    public DateTimeOffset? PublishedAtUtc { get; init; }

    /// <summary>Gets a value indicating whether the package declares lifecycle or install scripts.</summary>
    public bool HasInstallScripts { get; init; }

    /// <summary>Gets a value indicating whether the package is a security-holding placeholder package.</summary>
    public bool IsSecurityHolder { get; init; }

    /// <summary>Gets the optional explicit scope prefix (for example <c>"@internal"</c>).</summary>
    public string? Scope { get; init; }
}
