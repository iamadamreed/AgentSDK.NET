using System.Buffers;

namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Validates strongly-typed identifiers safe for use in NATS subject tokens,
/// JetStream stream names, key-value keys, and filesystem directory slots.
/// </summary>
public static class IdentifierGuard
{
    /// <summary>
    /// Maximum allowed identifier length in ASCII characters.
    /// </summary>
    public const int MaxLength = 64;

    private static readonly SearchValues<char> s_validChars =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_");

    private static readonly SearchValues<byte> s_validAsciiBytes =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_"u8);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> is 1..64 ASCII letters, digits, <c>'-'</c>, or <c>'_'</c>.
    /// </summary>
    /// <param name="value">The candidate identifier characters.</param>
    public static bool IsValid(ReadOnlySpan<char> value)
        => !value.IsEmpty
        && value.Length <= MaxLength
        && value.IndexOfAnyExcept(s_validChars) < 0;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="utf8"/> is 1..64 ASCII letters, digits, <c>'-'</c>, or <c>'_'</c>.
    /// </summary>
    /// <param name="utf8">The candidate identifier UTF-8 bytes.</param>
    public static bool IsValidUtf8(ReadOnlySpan<byte> utf8)
        => !utf8.IsEmpty
        && utf8.Length <= MaxLength
        && utf8.IndexOfAnyExcept(s_validAsciiBytes) < 0;

    /// <summary>
    /// Validates that <paramref name="value"/> is 1..64 ASCII letters, digits, <c>'-'</c>, or <c>'_'</c>.
    /// </summary>
    /// <param name="value">The candidate identifier string.</param>
    /// <param name="paramName">The caller parameter name reported on failure.</param>
    /// <returns>The validated identifier string.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="value"/> is empty, too long, or contains disallowed characters.</exception>
    public static string Validate(string value, string paramName)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            throw new ArgumentException($"{paramName} must be 1..{MaxLength} characters.", paramName);
        }

        if (value.AsSpan().IndexOfAnyExcept(s_validChars) >= 0)
        {
            throw new ArgumentException(
                $"{paramName} '{value}' may contain only ASCII letters, digits, '-' and '_'.",
                paramName);
        }

        return value;
    }
}
