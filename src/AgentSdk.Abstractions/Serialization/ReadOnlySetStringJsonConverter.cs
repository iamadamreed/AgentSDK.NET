using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Serialization;

/// <summary>
/// Opt-in AOT-safe JSON converter for <see cref="IReadOnlySet{T}"/> of strings that deduplicates using
/// <see cref="StringComparer.Ordinal"/> and writes entries in deterministic ordinal order.
/// </summary>
public sealed class ReadOnlySetStringJsonConverter : JsonConverter<IReadOnlySet<string>>
{
    /// <inheritdoc />
    public override IReadOnlySet<string> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return FrozenSet<string>.Empty;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected array token for IReadOnlySet<string>, got {reader.TokenType}.");
        }

        if (!reader.Read())
        {
            throw new JsonException("Unterminated JSON array while deserializing IReadOnlySet<string>.");
        }

        if (reader.TokenType == JsonTokenType.EndArray)
        {
            return FrozenSet<string>.Empty;
        }

        HashSet<string> set = new(StringComparer.Ordinal);
        do
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return set;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException($"Expected string element in IReadOnlySet<string> array, got {reader.TokenType}.");
            }

            string? item = reader.GetString();
            if (item is not null)
            {
                set.Add(item);
            }
        }
        while (reader.Read());

        throw new JsonException("Unterminated JSON array while deserializing IReadOnlySet<string>.");
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlySet<string> value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);

        writer.WriteStartArray();
        int count = value.Count;
        if (count == 0)
        {
            writer.WriteEndArray();
            return;
        }

        if (count == 1)
        {
            WriteSingle(writer, value);
            writer.WriteEndArray();
            return;
        }

        if (count == 2)
        {
            WritePairSorted(writer, value);
            writer.WriteEndArray();
            return;
        }

        string[] rented = ArrayPool<string>.Shared.Rent(count);
        int copied = 0;
        try
        {
            copied = CopyInto(value, rented);
            Span<string> span = rented.AsSpan(0, copied);
            span.Sort(StringComparer.Ordinal);
            foreach (string item in span)
            {
                writer.WriteStringValue(item);
            }
        }
        finally
        {
            rented.AsSpan(0, copied).Clear();
            ArrayPool<string>.Shared.Return(rented, clearArray: false);
        }

        writer.WriteEndArray();
    }

    private static void WriteSingle(Utf8JsonWriter writer, IReadOnlySet<string> value)
    {
        switch (value)
        {
            case HashSet<string> hashSet:
                foreach (string item in hashSet)
                {
                    writer.WriteStringValue(item);
                    return;
                }

                break;
            case FrozenSet<string> frozenSet:
                foreach (string item in frozenSet)
                {
                    writer.WriteStringValue(item);
                    return;
                }

                break;
            default:
                foreach (string item in value)
                {
                    writer.WriteStringValue(item);
                    return;
                }

                break;
        }
    }

    private static void WritePairSorted(Utf8JsonWriter writer, IReadOnlySet<string> value)
    {
        (string? first, string? second) = value switch
        {
            HashSet<string> hashSet => ReadPair(hashSet),
            FrozenSet<string> frozenSet => ReadPair(frozenSet),
            _ => ReadPairGeneric(value),
        };

        if (string.CompareOrdinal(first, second) <= 0)
        {
            writer.WriteStringValue(first);
            writer.WriteStringValue(second);
        }
        else
        {
            writer.WriteStringValue(second);
            writer.WriteStringValue(first);
        }
    }

    private static (string? First, string? Second) ReadPair(HashSet<string> set)
    {
        string? first = null;
        string? second = null;
        int index = 0;
        foreach (string item in set)
        {
            if (index++ == 0)
            {
                first = item;
            }
            else
            {
                second = item;
            }
        }

        return (first, second);
    }

    private static (string? First, string? Second) ReadPair(FrozenSet<string> set)
    {
        string? first = null;
        string? second = null;
        int index = 0;
        foreach (string item in set)
        {
            if (index++ == 0)
            {
                first = item;
            }
            else
            {
                second = item;
            }
        }

        return (first, second);
    }

    private static (string? First, string? Second) ReadPairGeneric(IReadOnlySet<string> set)
    {
        string? first = null;
        string? second = null;
        int index = 0;
        foreach (string item in set)
        {
            if (index++ == 0)
            {
                first = item;
            }
            else
            {
                second = item;
            }
        }

        return (first, second);
    }

    private static int CopyInto(IReadOnlySet<string> value, string[] destination)
    {
        int i = 0;
        switch (value)
        {
            case HashSet<string> hashSet:
                foreach (string item in hashSet)
                {
                    destination[i++] = item;
                }

                break;
            case FrozenSet<string> frozenSet:
                foreach (string item in frozenSet)
                {
                    destination[i++] = item;
                }

                break;
            default:
                foreach (string item in value)
                {
                    destination[i++] = item;
                }

                break;
        }

        return i;
    }
}
