using System.Buffers;
using System.Text;
using System.Text.Json;

namespace AgentSdk.Mcp;

/// <summary>
/// Zero-DOM single-pass <see cref="Utf8JsonReader"/> scanner that extracts JSON-RPC routing headers
/// (<c>method</c>, exact raw <c>id</c>, and <c>params.name</c>) while skipping large <c>arguments</c> subtrees.
/// </summary>
public static class McpJsonRpcHeaderScanner
{
    private const string MethodToolsCall = "tools/call";
    private const string MethodToolsList = "tools/list";
    private const string MethodInitialize = "initialize";
    private const string MethodInitialized = "notifications/initialized";
    private const string MethodPing = "ping";
    private const string MethodResourcesList = "resources/list";
    private const string MethodResourcesRead = "resources/read";
    private const string MethodPromptsList = "prompts/list";
    private const string MethodPromptsGet = "prompts/get";

    /// <summary>
    /// Scans <paramref name="utf8Json"/> in a single pass and extracts JSON-RPC request header metadata.
    /// Never throws <see cref="JsonException"/>; returns <see cref="ParsedMcpRpcRequest.Invalid"/> on malformed
    /// or non-object JSON payloads.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON-RPC request payload.</param>
    /// <returns>The parsed header snapshot.</returns>
    public static ParsedMcpRpcRequest ParseRequest(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json[3..];
        }

        if (utf8Json.IsEmpty)
        {
            return ParsedMcpRpcRequest.Invalid;
        }

        try
        {
            return ScanCore(utf8Json, new ReadOnlySequence<byte>());
        }
        catch (JsonException)
        {
            return ParsedMcpRpcRequest.Invalid;
        }
    }

    /// <summary>
    /// Scans a potentially multi-segment <paramref name="utf8Json"/> sequence in a single pass without
    /// flattening it into a contiguous array, extracting JSON-RPC request header metadata.
    /// Never throws <see cref="JsonException"/>; returns <see cref="ParsedMcpRpcRequest.Invalid"/> on malformed
    /// or non-object JSON payloads.
    /// </summary>
    /// <param name="utf8Json">Source UTF-8 JSON-RPC request sequence.</param>
    /// <returns>The parsed header snapshot.</returns>
    public static ParsedMcpRpcRequest ParseRequest(ReadOnlySequence<byte> utf8Json)
    {
        if (utf8Json.IsSingleSegment)
        {
            return ParseRequest(utf8Json.FirstSpan);
        }

        utf8Json = TrimLeadingBom(utf8Json);
        if (utf8Json.IsEmpty)
        {
            return ParsedMcpRpcRequest.Invalid;
        }

        try
        {
            return ScanSequenceCore(utf8Json);
        }
        catch (JsonException)
        {
            return ParsedMcpRpcRequest.Invalid;
        }
    }

    private static ReadOnlySequence<byte> TrimLeadingBom(ReadOnlySequence<byte> sequence)
    {
        if (sequence.Length < 3)
        {
            return sequence;
        }

        Span<byte> bom = stackalloc byte[3];
        sequence.Slice(0, 3).CopyTo(bom);
        return bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF
            ? sequence.Slice(3)
            : sequence;
    }

    private static ParsedMcpRpcRequest ScanCore(ReadOnlySpan<byte> utf8Json, ReadOnlySequence<byte> unusedSequence)
    {
        Utf8JsonReader reader = new(utf8Json);
        return ScanReader(ref reader, utf8Json, unusedSequence, isSequence: false);
    }

    private static ParsedMcpRpcRequest ScanSequenceCore(ReadOnlySequence<byte> utf8Json)
    {
        Utf8JsonReader reader = new(utf8Json);
        return ScanReader(ref reader, ReadOnlySpan<byte>.Empty, utf8Json, isSequence: true);
    }

    private static ParsedMcpRpcRequest ScanReader(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> contiguous,
        ReadOnlySequence<byte> sequence,
        bool isSequence)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return ParsedMcpRpcRequest.Invalid;
        }

        string? method = null;
        long idStart = -1;
        long idEnd = -1;
        string? paramsToolName = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return ParsedMcpRpcRequest.Invalid;
            }

            ProcessRootProperty(ref reader, ref method, ref idStart, ref idEnd, ref paramsToolName);
        }

        if (reader.Read())
        {
            return ParsedMcpRpcRequest.Invalid;
        }

        string? idRawJson = null;
        if (idStart >= 0 && idEnd >= idStart)
        {
            idRawJson = isSequence
                ? Encoding.UTF8.GetString(sequence.Slice(idStart, idEnd - idStart))
                : Encoding.UTF8.GetString(contiguous.Slice((int)idStart, (int)(idEnd - idStart)));
        }

        string? toolName = ReferenceEquals(method, MethodToolsCall)
            || string.Equals(method, MethodToolsCall, StringComparison.Ordinal)
            ? paramsToolName
            : null;
        return new ParsedMcpRpcRequest(true, method, idRawJson, toolName);
    }

    private static void ProcessRootProperty(
        ref Utf8JsonReader reader,
        ref string? method,
        ref long idStart,
        ref long idEnd,
        ref string? paramsToolName)
    {
        if (reader.ValueTextEquals("method"u8))
        {
            ReadMethodOrSkip(ref reader, ref method);
            return;
        }

        if (reader.ValueTextEquals("id"u8))
        {
            RecordRawTokenRange(ref reader, out idStart, out idEnd);
            return;
        }

        if (reader.ValueTextEquals("params"u8))
        {
            paramsToolName = ReadParamsToolName(ref reader);
            return;
        }

        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON payload.");
        }

        reader.Skip();
    }

    private static void ReadMethodOrSkip(ref Utf8JsonReader reader, ref string? target)
    {
        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON payload.");
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            target = null;
            reader.Skip();
            return;
        }

        if (reader.ValueTextEquals("tools/call"u8))
        {
            target = MethodToolsCall;
        }
        else if (reader.ValueTextEquals("tools/list"u8))
        {
            target = MethodToolsList;
        }
        else if (reader.ValueTextEquals("initialize"u8))
        {
            target = MethodInitialize;
        }
        else if (reader.ValueTextEquals("notifications/initialized"u8))
        {
            target = MethodInitialized;
        }
        else if (reader.ValueTextEquals("ping"u8))
        {
            target = MethodPing;
        }
        else if (reader.ValueTextEquals("resources/list"u8))
        {
            target = MethodResourcesList;
        }
        else if (reader.ValueTextEquals("resources/read"u8))
        {
            target = MethodResourcesRead;
        }
        else if (reader.ValueTextEquals("prompts/list"u8))
        {
            target = MethodPromptsList;
        }
        else if (reader.ValueTextEquals("prompts/get"u8))
        {
            target = MethodPromptsGet;
        }
        else
        {
            target = reader.GetString();
        }
    }

    private static void ReadStringOrSkip(ref Utf8JsonReader reader, ref string? target)
    {
        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON payload.");
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            target = reader.GetString();
            return;
        }

        target = null;
        reader.Skip();
    }

    private static void RecordRawTokenRange(ref Utf8JsonReader reader, out long start, out long end)
    {
        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON payload.");
        }

        start = reader.TokenStartIndex;
        reader.Skip();
        end = reader.BytesConsumed;
    }

    private static string? ReadParamsToolName(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON payload.");
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        string? toolName = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return toolName;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name inside params object.");
            }

            if (reader.ValueTextEquals("name"u8))
            {
                ReadStringOrSkip(ref reader, ref toolName);
            }
            else
            {
                if (!reader.Read())
                {
                    throw new JsonException("Unexpected end of JSON payload.");
                }

                reader.Skip();
            }
        }

        throw new JsonException("Unterminated params object.");
    }
}
