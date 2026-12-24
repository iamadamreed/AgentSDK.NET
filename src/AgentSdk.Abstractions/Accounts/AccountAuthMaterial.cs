using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Resolved authentication material for launching or resuming a session under a specific account slot.
/// </summary>
/// <remarks>
/// <see cref="SecretBytes"/> is redacted by <see cref="ToString"/> to prevent accidental credential leakage in logs.
/// </remarks>
public sealed record AccountAuthMaterial
{
    /// <summary>Gets the harness provider identifier.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the account slot identifier.</summary>
    public required AccountId AccountId { get; init; }

    /// <summary>Gets the authentication material kind.</summary>
    public required AccountAuthKind Kind { get; init; }

    /// <summary>Gets the raw secret bytes (never printed by <see cref="ToString"/>).</summary>
    public ReadOnlyMemory<byte> SecretBytes { get; init; }

    /// <summary>Gets the optional managed profile directory path.</summary>
    public string? ProfileDirectory { get; init; }

    /// <summary>Gets the optional external token command string.</summary>
    public string? AuthCommand { get; init; }

    /// <summary>Gets optional additional non-secret environment variables required for authentication.</summary>
    public IReadOnlyDictionary<string, string>? ExtraEnvironment { get; init; }

    /// <summary>Gets a value indicating whether file-descriptor delivery is preferred over fallback files or env vars.</summary>
    public bool PreferFileDescriptor { get; init; } = true;

    /// <summary>Gets the optional UTC expiration timestamp of the credential material.</summary>
    public DateTimeOffset? ExpiresAtUtc { get; init; }

    /// <summary>Gets the optional optimistic-concurrency version tag for committed updates.</summary>
    public string? VersionTag { get; init; }

    /// <summary>
    /// Appends non-secret record members to <paramref name="builder"/> while redacting <see cref="SecretBytes"/>.
    /// </summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Provider = ");
        builder.Append(Provider);
        builder.Append(", AccountId = ");
        builder.Append(AccountId);
        builder.Append(", Kind = ");
        builder.Append(Kind);
        builder.Append(", SecretBytes = [REDACTED (");
        builder.Append(SecretBytes.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(" bytes)]");
        builder.Append(", ProfileDirectory = ");
        builder.Append(ProfileDirectory);
        builder.Append(", AuthCommand = ");
        builder.Append(AuthCommand);
        builder.Append(", ExtraEnvironment = ");
        builder.Append(ExtraEnvironment);
        builder.Append(", PreferFileDescriptor = ");
        builder.Append(PreferFileDescriptor);
        builder.Append(", ExpiresAtUtc = ");
        builder.Append(ExpiresAtUtc);
        builder.Append(", VersionTag = ");
        builder.Append(VersionTag);
        return true;
    }
}
