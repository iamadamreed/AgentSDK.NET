namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Describes a content-addressed workspace bundle exported for cross-host transfer.
/// </summary>
public sealed record WorkspaceBundleManifest
{
    /// <summary>Gets the base Git commit SHA from which the bundle was exported.</summary>
    public required string BaseCommitSha { get; init; }

    /// <summary>Gets the HEAD Git commit SHA captured in the bundle.</summary>
    public required string HeadCommitSha { get; init; }

    /// <summary>Gets the optional object-store key for the verified Git bundle archive.</summary>
    public string? BundleObjectKey { get; init; }

    /// <summary>Gets the optional object-store key for tracked binary diff patch bytes.</summary>
    public string? TrackedPatchObjectKey { get; init; }

    /// <summary>Gets the optional object-store key for non-ignored untracked files archive.</summary>
    public string? UntrackedArchiveObjectKey { get; init; }

    /// <summary>Gets the SHA-256 hex digest of the exported bundle manifest payload.</summary>
    public required string ManifestSha256 { get; init; }

    /// <summary>Gets the UTC timestamp when the workspace bundle was captured.</summary>
    public DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>Gets the total transferred byte size across all bundle objects.</summary>
    public long TotalBytes { get; init; }
}
