using System.Security.Cryptography;

namespace AgentSdk.StageGates;

/// <summary>
/// Immutable record capturing the exact approved payload SHA-256 digest and schedule metadata
/// for a delayed undo-window release.
/// </summary>
public sealed record UndoWindowRecord
{
    /// <summary>Gets the unique identifier of the scheduled undo window.</summary>
    public required string ScheduleId { get; init; }

    /// <summary>Gets the destination NATS subject that will receive the payload upon release.</summary>
    public required string TargetSubject { get; init; }

    /// <summary>Gets the lowercase hexadecimal SHA-256 digest of the exact approved payload bytes.</summary>
    public required string PayloadSha256 { get; init; }

    /// <summary>Gets the UTC timestamp when the undo window elapses and release becomes eligible.</summary>
    public required DateTimeOffset ReleaseAtUtc { get; init; }

    /// <summary>Gets a value indicating whether this undo window was cancelled before release.</summary>
    public bool Cancelled { get; init; }

    /// <summary>
    /// Computes the lowercase hexadecimal SHA-256 digest for <paramref name="payload"/>.
    /// </summary>
    /// <param name="payload">The exact payload bytes to digest.</param>
    /// <returns>A 64-character lowercase hexadecimal SHA-256 digest string.</returns>
    public static string ComputeSha256Hex(ReadOnlySpan<byte> payload)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Verifies fail-closed that <paramref name="payload"/> matches <see cref="PayloadSha256"/>
    /// using a fixed-time digest comparison.
    /// </summary>
    /// <param name="payload">The candidate payload bytes to verify.</param>
    /// <returns><see langword="true"/> if the SHA-256 digest matches exactly; otherwise <see langword="false"/>.</returns>
    public bool VerifyExactBytes(ReadOnlySpan<byte> payload)
    {
        if (string.IsNullOrWhiteSpace(PayloadSha256)
            || PayloadSha256.Length != SHA256.HashSizeInBytes * 2)
        {
            return false;
        }

        byte[] expectedDigest;
        try
        {
            expectedDigest = Convert.FromHexString(PayloadSha256);
        }
        catch (FormatException)
        {
            return false;
        }

        Span<byte> actualDigest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, actualDigest);
        return CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest);
    }
}
