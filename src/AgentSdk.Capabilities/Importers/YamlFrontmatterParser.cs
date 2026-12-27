using System.Buffers;
using System.Text;
using VYaml.Parser;

namespace AgentSdk.Capabilities.Importers;

internal static class YamlFrontmatterParser
{
    public readonly record struct FrontmatterData(
        Dictionary<string, List<string>> Fields,
        HashSet<string> PreParsedListKeys,
        string Body);

    public static FrontmatterData Parse(string markdown)
    {
        Dictionary<string, List<string>> fields = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> preParsedListKeys = new(StringComparer.OrdinalIgnoreCase);
        string normalized = markdown.Contains('\r')
            ? markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            : markdown;

        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return new FrontmatterData(fields, preParsedListKeys, normalized);
        }

        int closingIndex = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        int bodyOffset;
        if (closingIndex >= 0)
        {
            bodyOffset = closingIndex + 5;
        }
        else if (normalized.EndsWith("\n---", StringComparison.Ordinal))
        {
            closingIndex = normalized.Length - 4;
            bodyOffset = normalized.Length;
        }
        else
        {
            return new FrontmatterData(fields, preParsedListKeys, normalized);
        }

        string header = normalized[4..closingIndex];
        string body = bodyOffset <= normalized.Length ? normalized[bodyOffset..] : string.Empty;
        ParseHeader(header, fields, preParsedListKeys);
        return new FrontmatterData(fields, preParsedListKeys, body);
    }

    public static string? FirstScalar(Dictionary<string, List<string>> fields, string key)
    {
        if (fields.TryGetValue(key, out List<string>? values) && values.Count > 0)
        {
            string first = values[0].Trim();
            return first.Length > 0 ? first : null;
        }

        return null;
    }

    public static IEnumerable<string> ExpandListField(FrontmatterData frontmatter, string key)
    {
        if (!frontmatter.Fields.TryGetValue(key, out List<string>? values))
        {
            yield break;
        }

        if (frontmatter.PreParsedListKeys.Contains(key))
        {
            foreach (string entry in values)
            {
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    yield return entry.Trim();
                }
            }

            yield break;
        }

        foreach (string entry in values)
        {
            if (entry.Contains(',', StringComparison.Ordinal))
            {
                foreach (string part in SplitInlineList(entry))
                {
                    if (part.Length > 0)
                    {
                        yield return part;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry))
            {
                yield return entry.Trim();
            }
        }
    }

    private static void ParseHeader(
        string header,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(header.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(header, rented);
            Memory<byte> memory = new(rented, 0, written);
            YamlParser parser = YamlParser.FromBytes(memory);
            ReadTopLevelMapping(ref parser, memory.Span, fields, preParsedListKeys);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ReadTopLevelMapping(
        ref YamlParser parser,
        ReadOnlySpan<byte> headerBytes,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        while (!parser.End && parser.CurrentEventType is ParseEventType.Nothing or ParseEventType.StreamStart or ParseEventType.DocumentStart)
        {
            if (!parser.Read())
            {
                return;
            }
        }

        if (parser.End || parser.CurrentEventType != ParseEventType.MappingStart || !parser.Read())
        {
            return;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            if (parser.CurrentEventType != ParseEventType.Scalar)
            {
                SkipMappingEntry(ref parser);
                continue;
            }

            string? key = parser.ReadScalarAsString();
            if (parser.End || parser.CurrentEventType == ParseEventType.MappingEnd)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                parser.SkipCurrentNode();
                continue;
            }

            ReadMappingValue(ref parser, headerBytes, key.Trim(), fields, preParsedListKeys);
        }
    }

    private static void SkipMappingEntry(ref YamlParser parser)
    {
        parser.SkipCurrentNode();
        if (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            parser.SkipCurrentNode();
        }
    }

    private static void ReadMappingValue(
        ref YamlParser parser,
        ReadOnlySpan<byte> headerBytes,
        string key,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        switch (parser.CurrentEventType)
        {
            case ParseEventType.SequenceStart:
                fields[key] = ReadSequenceScalars(ref parser);
                preParsedListKeys.Add(key);
                break;

            case ParseEventType.Scalar:
                ReadScalarValue(ref parser, headerBytes, key, fields, preParsedListKeys);
                break;

            default:
                parser.SkipCurrentNode();
                break;
        }
    }

    private static List<string> ReadSequenceScalars(ref YamlParser parser)
    {
        List<string> items = [];
        if (!parser.Read())
        {
            return items;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.SequenceEnd)
        {
            if (parser.CurrentEventType == ParseEventType.Scalar)
            {
                string? item = parser.IsNullScalar() ? null : parser.GetScalarAsString();
                parser.Read();
                if (!string.IsNullOrEmpty(item))
                {
                    items.Add(item);
                }
            }
            else
            {
                parser.SkipCurrentNode();
            }
        }

        if (!parser.End && parser.CurrentEventType == ParseEventType.SequenceEnd)
        {
            parser.Read();
        }

        return items;
    }

    private static void ReadScalarValue(
        ref YamlParser parser,
        ReadOnlySpan<byte> headerBytes,
        string key,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        bool isNull = parser.IsNullScalar();
        bool isQuotedOrBlock = !isNull && IsQuotedOrBlockScalar(headerBytes, parser.CurrentEventStart, parser.CurrentEventEnd);
        string? value = isNull ? null : parser.GetScalarAsString();
        parser.Read();

        if (value is null)
        {
            fields[key] = [];
            preParsedListKeys.Remove(key);
            return;
        }

        fields[key] = [value];
        if (isQuotedOrBlock)
        {
            preParsedListKeys.Add(key);
        }
        else
        {
            preParsedListKeys.Remove(key);
        }
    }

    private static bool IsQuotedOrBlockScalar(ReadOnlySpan<byte> utf8, Marker start, Marker end)
    {
        int startPos = Math.Clamp(start.Position, 0, utf8.Length);
        int endPos = Math.Clamp(end.Position, startPos, utf8.Length);
        for (int i = startPos; i < endPos; i++)
        {
            byte b = utf8[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b is (byte)'"' or (byte)'\'' or (byte)'|' or (byte)'>';
        }

        return false;
    }

    private static List<string> SplitInlineList(string content)
    {
        List<string> items = [];
        StringBuilder current = new();
        char? quote = null;
        int parenDepth = 0;

        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (quote.HasValue)
            {
                if (c == '\\' && i + 1 < content.Length)
                {
                    current.Append(content[++i]);
                }
                else if (c == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == ',' && parenDepth == 0)
            {
                FlushTrimmedItem(items, current);
            }
            else
            {
                if (c == '(')
                {
                    parenDepth++;
                }
                else if (c == ')' && parenDepth > 0)
                {
                    parenDepth--;
                }

                current.Append(c);
            }
        }

        FlushTrimmedItem(items, current);
        return items;
    }

    private static void FlushTrimmedItem(List<string> items, StringBuilder current)
    {
        string item = current.ToString().Trim();
        if (item.Length > 0)
        {
            items.Add(item);
        }

        current.Clear();
    }
}
