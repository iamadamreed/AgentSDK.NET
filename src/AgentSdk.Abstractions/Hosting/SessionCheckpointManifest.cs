using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Describes a portable, credential-free session checkpoint captured on sleep for cross-host resume.
/// </summary>
public sealed record SessionCheckpointManifest
{
    /// <summary>Gets the owning session identifier.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Gets the provider identifier owning this checkpoint format.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the agent process epoch at which the checkpoint was captured.</summary>
    public ulong AgentEpoch { get; init; }

    /// <summary>Gets the provider-native vendor session identifier.</summary>
    public string? VendorSessionId { get; init; }

    /// <summary>Gets the original encoded working directory token used by the source harness.</summary>
    public string? SourceEncodedWorkingDirectory { get; init; }

    /// <summary>Gets the immutable object-store key for the compressed checkpoint archive.</summary>
    public required string ObjectKey { get; init; }

    /// <summary>Gets the SHA-256 hex digest of the compressed checkpoint archive.</summary>
    public required string Sha256 { get; init; }

    /// <summary>Gets the byte length of the compressed checkpoint archive.</summary>
    public long SizeBytes { get; init; }

    /// <summary>Gets the UTC timestamp when the checkpoint was stored.</summary>
    public DateTimeOffset CreatedAtUtc { get; init; }
}
