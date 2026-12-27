using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue;

/// <summary>
/// AOT-safe JSON converter for <see cref="IReadOnlySet{T}"/> of <see cref="AccountId"/> that writes
/// entries in deterministic ordinal order with zero-allocation 0/1/2 fast paths and pooled sorting.
/// </summary>
public sealed class ReadOnlySetAccountIdJsonConverter : JsonConverter<IReadOnlySet<AccountId>>
{
    /// <inheritdoc />
    public override IReadOnlySet<AccountId> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return FrozenSet<AccountId>.Empty;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected array token for IReadOnlySet<AccountId>, got {reader.TokenType}.");
        }

        if (!reader.Read())
        {
            throw new JsonException("Unterminated JSON array while deserializing IReadOnlySet<AccountId>.");
        }

        if (reader.TokenType == JsonTokenType.EndArray)
        {
            return FrozenSet<AccountId>.Empty;
        }

        HashSet<AccountId> set = [];
        do
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return set;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException($"Expected string element in IReadOnlySet<AccountId> array, got {reader.TokenType}.");
            }

            string? item = reader.GetString();
            if (!string.IsNullOrWhiteSpace(item))
            {
                set.Add(new AccountId(item));
            }
        }
        while (reader.Read());

        throw new JsonException("Unterminated JSON array while deserializing IReadOnlySet<AccountId>.");
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlySet<AccountId> value,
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

        AccountId[] rented = ArrayPool<AccountId>.Shared.Rent(count);
        int copied = 0;
        try
        {
            copied = CopyInto(value, rented);
            Span<AccountId> span = rented.AsSpan(0, copied);
            span.Sort(static (left, right) => string.CompareOrdinal(left.Value, right.Value));
            foreach (AccountId item in span)
            {
                writer.WriteStringValue(item.Value);
            }
        }
        finally
        {
            rented.AsSpan(0, copied).Clear();
            ArrayPool<AccountId>.Shared.Return(rented, clearArray: false);
        }

        writer.WriteEndArray();
    }

    private static void WriteSingle(Utf8JsonWriter writer, IReadOnlySet<AccountId> value)
    {
        switch (value)
        {
            case HashSet<AccountId> hashSet:
                foreach (AccountId item in hashSet)
                {
                    writer.WriteStringValue(item.Value);
                    return;
                }

                break;
            case FrozenSet<AccountId> frozenSet:
                foreach (AccountId item in frozenSet)
                {
                    writer.WriteStringValue(item.Value);
                    return;
                }

                break;
            default:
                foreach (AccountId item in value)
                {
                    writer.WriteStringValue(item.Value);
                    return;
                }

                break;
        }
    }

    private static void WritePairSorted(Utf8JsonWriter writer, IReadOnlySet<AccountId> value)
    {
        (AccountId first, AccountId second) = value switch
        {
            HashSet<AccountId> hashSet => ReadPair(hashSet),
            FrozenSet<AccountId> frozenSet => ReadPair(frozenSet),
            _ => ReadPairGeneric(value),
        };

        if (string.CompareOrdinal(first.Value, second.Value) <= 0)
        {
            writer.WriteStringValue(first.Value);
            writer.WriteStringValue(second.Value);
        }
        else
        {
            writer.WriteStringValue(second.Value);
            writer.WriteStringValue(first.Value);
        }
    }

    private static (AccountId First, AccountId Second) ReadPair(HashSet<AccountId> set)
    {
        AccountId first = default;
        AccountId second = default;
        int index = 0;
        foreach (AccountId item in set)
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

    private static (AccountId First, AccountId Second) ReadPair(FrozenSet<AccountId> set)
    {
        AccountId first = default;
        AccountId second = default;
        int index = 0;
        foreach (AccountId item in set)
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

    private static (AccountId First, AccountId Second) ReadPairGeneric(IReadOnlySet<AccountId> set)
    {
        AccountId first = default;
        AccountId second = default;
        int index = 0;
        foreach (AccountId item in set)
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

    private static int CopyInto(IReadOnlySet<AccountId> value, AccountId[] destination)
    {
        int i = 0;
        switch (value)
        {
            case HashSet<AccountId> hashSet:
                foreach (AccountId item in hashSet)
                {
                    destination[i++] = item;
                }

                break;
            case FrozenSet<AccountId> frozenSet:
                foreach (AccountId item in frozenSet)
                {
                    destination[i++] = item;
                }

                break;
            default:
                foreach (AccountId item in value)
                {
                    destination[i++] = item;
                }

                break;
        }

        return i;
    }
}
