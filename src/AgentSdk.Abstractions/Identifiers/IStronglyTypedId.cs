namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Common contract implemented by <see cref="StronglyTypedIdAttribute"/> value types,
/// enabling AOT-safe generic bare-string JSON conversion via <see cref="StronglyTypedIdJsonConverter{TId}"/>.
/// </summary>
/// <typeparam name="TSelf">The concrete identifier struct type.</typeparam>
public interface IStronglyTypedId<TSelf> : ISpanParsable<TSelf>, ISpanFormattable, IUtf8SpanFormattable
    where TSelf : struct, IStronglyTypedId<TSelf>
{
    /// <summary>Gets the underlying raw identifier value.</summary>
    string Value { get; }

    /// <summary>
    /// Attempts to parse an identifier directly from raw UTF-8 bytes without allocating a string on invalid input.
    /// </summary>
    /// <param name="utf8">The UTF-8 byte sequence to parse.</param>
    /// <param name="result">When this method returns <see langword="true"/>, contains the parsed identifier.</param>
    /// <returns><see langword="true"/> if <paramref name="utf8"/> represents a valid identifier; otherwise <see langword="false"/>.</returns>
    static abstract bool TryParseUtf8(ReadOnlySpan<byte> utf8, out TSelf result);
}
