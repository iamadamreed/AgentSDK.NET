using System.Buffers;
using System.Text;
using System.Text.Json;

namespace AgentSdk.Mcp;

/// <summary>
/// Writes JSON payloads with object keys recursively sorted using <see cref="StringComparer.Ordinal"/>
/// and <c>tools</c> arrays sorted by <c>name</c> so prompt caches stay stable across reconnects.
/// </summary>
public static class DeterministicSchemaWriter
{
    /// <summary>
    /// Canonicalizes a JSON string into compact UTF-8 JSON with sorted object keys and sorted <c>tools</c> arrays.
    /// </summary>
    /// <param name="json">Source JSON text.</param>
    /// <returns>Canonicalized JSON text.</returns>
    public static string CanonicalizeJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        using JsonDocument document = JsonDocument.Parse(json);
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            WriteCanonicalElement(writer, document.RootElement);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Canonicalizes UTF-8 JSON bytes with sorted object keys and sorted <c>tools</c> arrays.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON bytes.</param>
    /// <returns>Canonicalized UTF-8 JSON bytes.</returns>
    public static byte[] CanonicalizeUtf8(ReadOnlySpan<byte> utf8Json)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(utf8Json.Length);
        try
        {
            utf8Json.CopyTo(rented);
            ArrayBufferWriter<byte> buffer = new(utf8Json.Length);
            WriteCanonicalUtf8(rented.AsMemory(0, utf8Json.Length), buffer);
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Canonicalizes UTF-8 JSON bytes directly into <paramref name="destination"/>, optionally filtering
    /// <c>result.tools</c> entries in a single pass before sorting.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON bytes.</param>
    /// <param name="destination">Target buffer writer receiving compact canonical UTF-8 JSON.</param>
    /// <param name="toolFilter">Optional predicate allowing named tools inside <c>result.tools</c>.</param>
    internal static void WriteCanonicalUtf8(
        ReadOnlyMemory<byte> utf8Json,
        IBufferWriter<byte> destination,
        Func<string, bool>? toolFilter = null) =>
        WriteCanonicalUtf8(new ReadOnlySequence<byte>(utf8Json), destination, toolFilter);

    /// <summary>
    /// Canonicalizes a potentially multi-segment UTF-8 JSON sequence directly into <paramref name="destination"/>
    /// without copying into a contiguous buffer, optionally filtering <c>result.tools</c> entries in a single pass
    /// before sorting.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON sequence.</param>
    /// <param name="destination">Target buffer writer receiving compact canonical UTF-8 JSON.</param>
    /// <param name="toolFilter">Optional predicate allowing named tools inside <c>result.tools</c>.</param>
    internal static void WriteCanonicalUtf8(
        ReadOnlySequence<byte> utf8Json,
        IBufferWriter<byte> destination,
        Func<string, bool>? toolFilter = null)
    {
        ArgumentNullException.ThrowIfNull(destination);

        using JsonDocument document = JsonDocument.Parse(utf8Json);
        using Utf8JsonWriter writer = new(destination);
        WriteCanonicalElementCore(writer, document.RootElement, currentPropertyName: null, depth: 0, inResult: false, toolFilter);
    }

    /// <summary>
    /// Recursively writes <paramref name="element"/> to <paramref name="writer"/> with object keys sorted
    /// using <see cref="StringComparer.Ordinal"/> and <c>tools</c> arrays sorted by <c>name</c>.
    /// </summary>
    /// <param name="writer">Destination JSON writer.</param>
    /// <param name="element">Source JSON element.</param>
    /// <param name="currentPropertyName">Optional enclosing property name (used to detect <c>tools</c> arrays).</param>
    public static void WriteCanonicalElement(
        Utf8JsonWriter writer,
        JsonElement element,
        string? currentPropertyName = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        WriteCanonicalElementCore(writer, element, currentPropertyName, depth: 0, inResult: false, toolFilter: null);
    }

    private static void WriteCanonicalElementCore(
        Utf8JsonWriter writer,
        JsonElement element,
        string? currentPropertyName,
        int depth,
        bool inResult,
        Func<string, bool>? toolFilter)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteCanonicalObject(writer, element, depth, inResult, toolFilter);
                break;

            case JsonValueKind.Array:
                WriteCanonicalArray(writer, element, currentPropertyName, depth, inResult, toolFilter);
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteCanonicalObject(
        Utf8JsonWriter writer,
        JsonElement obj,
        int depth,
        bool inResult,
        Func<string, bool>? toolFilter)
    {
        List<JsonProperty> properties = [];
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            properties.Add(property);
        }

        properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));

        writer.WriteStartObject();
        foreach (JsonProperty property in properties)
        {
            bool childInResult = depth == 0
                ? string.Equals(property.Name, "result", StringComparison.Ordinal)
                : inResult && depth == 1 && string.Equals(property.Name, "tools", StringComparison.Ordinal);

            writer.WritePropertyName(property.Name);
            WriteCanonicalElementCore(writer, property.Value, property.Name, depth + 1, childInResult, toolFilter);
        }

        writer.WriteEndObject();
    }

    private static void WriteCanonicalArray(
        Utf8JsonWriter writer,
        JsonElement array,
        string? currentPropertyName,
        int depth,
        bool inResult,
        Func<string, bool>? toolFilter)
    {
        writer.WriteStartArray();

        if (string.Equals(currentPropertyName, "tools", StringComparison.Ordinal))
        {
            bool applyFilter = toolFilter is not null && inResult && depth == 2;
            List<JsonElement> items = [];
            bool allNamedObjects = true;

            foreach (JsonElement item in array.EnumerateArray())
            {
                if (applyFilter)
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("name", out JsonElement filterNameProp)
                        || filterNameProp.ValueKind != JsonValueKind.String
                        || filterNameProp.GetString() is not { } toolName
                        || !toolFilter!(toolName))
                    {
                        continue;
                    }
                }

                items.Add(item);
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("name", out JsonElement nameProp)
                    || nameProp.ValueKind != JsonValueKind.String)
                {
                    allNamedObjects = false;
                }
            }

            if (allNamedObjects && items.Count > 1)
            {
                items.Sort(static (left, right) => string.CompareOrdinal(
                    left.GetProperty("name").GetString(),
                    right.GetProperty("name").GetString()));
            }

            foreach (JsonElement item in items)
            {
                WriteCanonicalElementCore(writer, item, currentPropertyName: null, depth + 1, inResult: false, toolFilter: null);
            }
        }
        else
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                WriteCanonicalElementCore(writer, item, currentPropertyName: null, depth + 1, inResult: false, toolFilter: null);
            }
        }

        writer.WriteEndArray();
    }
}
