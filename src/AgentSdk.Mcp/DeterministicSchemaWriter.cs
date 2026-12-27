using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.IO;

namespace AgentSdk.Mcp;

/// <summary>
/// Writes JSON payloads with object keys recursively sorted using <see cref="StringComparer.Ordinal"/>
/// and <c>tools</c> arrays sorted by <c>name</c> so prompt caches stay stable across reconnects.
/// </summary>
public static class DeterministicSchemaWriter
{
    private const int MaxRetainedScratchCapacity = 256;

    [ThreadStatic]
    private static List<JsonProperty>? t_propertyScratch;

    [ThreadStatic]
    private static List<(string Name, JsonElement Element)>? t_toolScratch;

    /// <summary>
    /// Canonicalizes a JSON string into compact UTF-8 JSON with sorted object keys and sorted <c>tools</c> arrays.
    /// </summary>
    /// <param name="json">Source JSON text.</param>
    /// <returns>Canonicalized JSON text.</returns>
    public static string CanonicalizeJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        using JsonDocument document = JsonDocument.Parse(json);
        using RecyclableMemoryStream output = McpRecyclableStreams.Manager.GetStream("mcp.canonical");
        Utf8JsonWriter writer = McpRecyclableStreams.RentWriter(output);
        try
        {
            WriteCanonicalElementCore(writer, document.RootElement, isToolsArray: false, depth: 0, inResult: false, toolFilter: null);
            writer.Flush();
        }
        finally
        {
            McpRecyclableStreams.ReturnWriter(writer);
        }

        return McpRecyclableStreams.GetString(output.GetReadOnlySequence());
    }

    /// <summary>
    /// Canonicalizes UTF-8 JSON bytes with sorted object keys and sorted <c>tools</c> arrays.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON bytes.</param>
    /// <returns>Canonicalized UTF-8 JSON bytes.</returns>
    public static byte[] CanonicalizeUtf8(ReadOnlySpan<byte> utf8Json)
    {
        using RecyclableMemoryStream output = McpRecyclableStreams.Manager.GetStream("mcp.canonical");
        WriteCanonicalUtf8(utf8Json, output);
        return McpRecyclableStreams.CopySequenceToArray(output.GetReadOnlySequence());
    }

    /// <summary>
    /// Canonicalizes UTF-8 JSON bytes directly into <paramref name="destination"/>, optionally filtering
    /// <c>result.tools</c> entries in a single pass before sorting.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON bytes.</param>
    /// <param name="destination">Target buffer writer receiving compact canonical UTF-8 JSON.</param>
    /// <param name="toolFilter">Optional predicate allowing named tools inside <c>result.tools</c>.</param>
    internal static void WriteCanonicalUtf8(
        ReadOnlySpan<byte> utf8Json,
        IBufferWriter<byte> destination,
        Func<string, bool>? toolFilter = null)
    {
        ArgumentNullException.ThrowIfNull(destination);

        byte[] rented = ArrayPool<byte>.Shared.Rent(utf8Json.Length);
        try
        {
            utf8Json.CopyTo(rented);
            WriteCanonicalUtf8(new ReadOnlyMemory<byte>(rented, 0, utf8Json.Length), destination, toolFilter);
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
        Func<string, bool>? toolFilter = null)
    {
        ArgumentNullException.ThrowIfNull(destination);

        using JsonDocument document = JsonDocument.Parse(utf8Json);
        WriteCanonicalDocument(document, destination, toolFilter);
    }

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
        WriteCanonicalDocument(document, destination, toolFilter);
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
        bool isToolsArray = string.Equals(currentPropertyName, "tools", StringComparison.Ordinal);
        WriteCanonicalElementCore(writer, element, isToolsArray, depth: 0, inResult: false, toolFilter: null);
    }

    private static void WriteCanonicalDocument(
        JsonDocument document,
        IBufferWriter<byte> destination,
        Func<string, bool>? toolFilter)
    {
        Utf8JsonWriter writer = McpRecyclableStreams.RentWriter(destination);
        try
        {
            WriteCanonicalElementCore(writer, document.RootElement, isToolsArray: false, depth: 0, inResult: false, toolFilter);
            writer.Flush();
        }
        finally
        {
            McpRecyclableStreams.ReturnWriter(writer);
        }
    }

    private static void WriteCanonicalElementCore(
        Utf8JsonWriter writer,
        JsonElement element,
        bool isToolsArray,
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
                WriteCanonicalArray(writer, element, isToolsArray, depth, inResult, toolFilter);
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
        List<JsonProperty> scratch = t_propertyScratch ??= [];
        int start = scratch.Count;
        try
        {
            foreach (JsonProperty property in obj.EnumerateObject())
            {
                scratch.Add(property);
            }

            int count = scratch.Count - start;
            if (count > 1)
            {
                CollectionsMarshal.AsSpan(scratch).Slice(start, count).Sort(CompareJsonProperties);
            }

            writer.WriteStartObject();
            for (int i = 0; i < count; i++)
            {
                // Index via scratch[] because recursive calls may grow the backing list.
                JsonProperty property = scratch[start + i];
                bool childIsTools = property.NameEquals("tools"u8);
                bool childInResult = depth == 0
                    ? property.NameEquals("result"u8)
                    : inResult && depth == 1 && childIsTools;

                WritePropertyNameFast(writer, property);
                WriteCanonicalElementCore(writer, property.Value, childIsTools, depth + 1, childInResult, toolFilter);
            }

            writer.WriteEndObject();
        }
        finally
        {
            int added = scratch.Count - start;
            if (added > 0)
            {
                scratch.RemoveRange(start, added);
            }

            if (start == 0 && scratch.Capacity > MaxRetainedScratchCapacity)
            {
                t_propertyScratch = null;
            }
        }
    }

    private static void WritePropertyNameFast(Utf8JsonWriter writer, JsonProperty property)
    {
        ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8PropertyName(property);
        if (Ascii.IsValid(raw) && !raw.Contains((byte)'\\'))
        {
            writer.WritePropertyName(raw);
            return;
        }

        writer.WritePropertyName(property.Name);
    }

    private static int CompareJsonProperties(JsonProperty left, JsonProperty right)
    {
        ReadOnlySpan<byte> leftRaw = JsonMarshal.GetRawUtf8PropertyName(left);
        ReadOnlySpan<byte> rightRaw = JsonMarshal.GetRawUtf8PropertyName(right);
        if (Ascii.IsValid(leftRaw)
            && Ascii.IsValid(rightRaw)
            && !leftRaw.Contains((byte)'\\')
            && !rightRaw.Contains((byte)'\\'))
        {
            return leftRaw.SequenceCompareTo(rightRaw);
        }

        return string.CompareOrdinal(left.Name, right.Name);
    }

    private static void WriteCanonicalArray(
        Utf8JsonWriter writer,
        JsonElement array,
        bool isToolsArray,
        int depth,
        bool inResult,
        Func<string, bool>? toolFilter)
    {
        writer.WriteStartArray();

        if (isToolsArray)
        {
            WriteCanonicalToolsArray(writer, array, depth, inResult, toolFilter);
        }
        else
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                WriteCanonicalElementCore(writer, item, isToolsArray: false, depth + 1, inResult: false, toolFilter: null);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteCanonicalToolsArray(
        Utf8JsonWriter writer,
        JsonElement array,
        int depth,
        bool inResult,
        Func<string, bool>? toolFilter)
    {
        bool applyFilter = toolFilter is not null && inResult && depth == 2;
        List<(string Name, JsonElement Element)> scratch = t_toolScratch ??= [];
        int start = scratch.Count;
        bool allNamedObjects = true;

        try
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                string? toolName = null;
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("name"u8, out JsonElement nameProp)
                    && nameProp.ValueKind == JsonValueKind.String)
                {
                    toolName = nameProp.GetString();
                }

                if (applyFilter && (toolName is null || !toolFilter!(toolName)))
                {
                    continue;
                }

                if (toolName is null)
                {
                    allNamedObjects = false;
                }

                scratch.Add((toolName ?? string.Empty, item));
            }

            int count = scratch.Count - start;
            if (allNamedObjects && count > 1)
            {
                CollectionsMarshal.AsSpan(scratch).Slice(start, count).Sort(static (left, right) =>
                    string.CompareOrdinal(left.Name, right.Name));
            }

            for (int i = 0; i < count; i++)
            {
                WriteCanonicalElementCore(writer, scratch[start + i].Element, isToolsArray: false, depth + 1, inResult: false, toolFilter: null);
            }
        }
        finally
        {
            int added = scratch.Count - start;
            if (added > 0)
            {
                scratch.RemoveRange(start, added);
            }

            if (start == 0 && scratch.Capacity > MaxRetainedScratchCapacity)
            {
                t_toolScratch = null;
            }
        }
    }
}
