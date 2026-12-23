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

        foreach (char ch in value)
        {
            bool valid = ch is '-' or '_'
                || ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'z'
                || ch is >= 'A' and <= 'Z';

            if (!valid)
            {
                throw new ArgumentException(
                    $"{paramName} '{value}' may contain only ASCII letters, digits, '-' and '_'.",
                    paramName);
            }
        }

        return value;
    }
}
