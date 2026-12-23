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
        using JsonDocument document = JsonDocument.Parse(utf8Json.ToArray());
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            WriteCanonicalElement(writer, document.RootElement);
        }

        return buffer.WrittenSpan.ToArray();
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

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteCanonicalObject(writer, element);
                break;

            case JsonValueKind.Array:
                WriteCanonicalArray(writer, element, currentPropertyName);
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteCanonicalObject(Utf8JsonWriter writer, JsonElement obj)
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
            writer.WritePropertyName(property.Name);
            WriteCanonicalElement(writer, property.Value, property.Name);
        }

        writer.WriteEndObject();
    }

    private static void WriteCanonicalArray(
        Utf8JsonWriter writer,
        JsonElement array,
        string? currentPropertyName)
    {
        writer.WriteStartArray();

        if (string.Equals(currentPropertyName, "tools", StringComparison.Ordinal))
        {
            List<JsonElement> items = [];
            bool allNamedObjects = true;

            foreach (JsonElement item in array.EnumerateArray())
            {
                items.Add(item);
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("name", out JsonElement nameProp) ||
                    nameProp.ValueKind != JsonValueKind.String)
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
                WriteCanonicalElement(writer, item);
            }
        }
        else
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                WriteCanonicalElement(writer, item);
            }
        }

        writer.WriteEndArray();
    }
}
