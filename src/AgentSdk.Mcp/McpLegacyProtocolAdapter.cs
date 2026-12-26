using System.Buffers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.IO;

namespace AgentSdk.Mcp;

internal static class McpLegacyProtocolAdapter
{
    private const string ProtocolVersionHeader = "MCP-Protocol-Version";
    private const string LegacyInitResultJson =
        """{"capabilities":{"tools":{"listChanged":false}},"protocolVersion":"2026-07-28","serverInfo":{"name":"AgentSdk.Mcp","version":"1.0.0"}}""";

    public static bool TryAdaptLegacyRequest(
        HttpContext context,
        byte[] requestBytes,
        out bool isLegacyInitialize,
        out string? initIdRawJson,
        out byte[] forwardBytes)
    {
        isLegacyInitialize = false;
        initIdRawJson = null;
        forwardBytes = requestBytes;

        if (context.Request.Headers.ContainsKey(ProtocolVersionHeader))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBytes);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("method"u8, out JsonElement methodProp)
                || methodProp.ValueKind != JsonValueKind.String
                || methodProp.GetString() is not { Length: > 0 } method)
            {
                return true;
            }

            if (string.Equals(method, "initialize", StringComparison.Ordinal)
                && root.TryGetProperty("id"u8, out JsonElement idProp))
            {
                isLegacyInitialize = true;
                initIdRawJson = idProp.GetRawText();
                return true;
            }

            if (HasProtocolVersionMeta(root))
            {
                return true;
            }

            ApplyLegacyMcpHeaders(context.Request.Headers, root, method);
            forwardBytes = InjectProtocolVersionMeta(root);
            return true;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    public static async Task WriteLegacyInitializeResponseAsync(
        HttpResponse response,
        string idRawJson,
        CancellationToken ct)
    {
        // Keys are written directly in Ordinal order (id, jsonrpc, result) with pre-sorted resultJson.
        ArrayBufferWriter<byte> buffer = new(idRawJson.Length + LegacyInitResultJson.Length + 32);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id"u8);
            writer.WriteRawValue(idRawJson);
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("result"u8);
            writer.WriteRawValue(LegacyInitResultJson);
            writer.WriteEndObject();
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.Headers[ProtocolVersionHeader] = WorkerMcpServer.ProtocolVersion;
        response.ContentType = "application/json";
        response.ContentLength = buffer.WrittenCount;
        await response.Body.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    public static async Task WriteAdaptedMcpResponseAsync(
        HttpContext context,
        RecyclableMemoryStream responseBuffer,
        bool callerAcceptsSse,
        bool isLegacyEnvelope,
        Stream originalBody)
    {
        string contentType = context.Response.ContentType ?? string.Empty;
        bool isSse = contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
        bool isJson = contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);

        if (isLegacyEnvelope
            && context.Response.StatusCode == StatusCodes.Status404NotFound
            && responseBuffer.Length > 0
            && (isSse || isJson))
        {
            // ModelContextProtocol.AspNetCore 2.5.0 maps -32601 to HTTP 404 in 2026-07-28 mode;
            // preserve HTTP 200 JSON-RPC error envelope for legacy callers without MCP-Protocol-Version.
            context.Response.StatusCode = StatusCodes.Status200OK;
        }

        if (context.Response.StatusCode == StatusCodes.Status200OK)
        {
            context.Response.Headers[ProtocolVersionHeader] = WorkerMcpServer.ProtocolVersion;
        }

        if (responseBuffer.Length == 0)
        {
            return;
        }

        if (isSse && !callerAcceptsSse)
        {
            await WriteSseAsCanonicalJsonAsync(context.Response, responseBuffer, originalBody, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (isSse)
        {
            await WriteCanonicalSseAsync(context.Response, responseBuffer, originalBody, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        ReadOnlySequence<byte> raw = responseBuffer.GetReadOnlySequence();
        if (isJson && McpRecyclableStreams.TryGetFirstByte(raw, out byte firstByte) && firstByte is (byte)'{' or (byte)'[')
        {
            await WriteCanonicalSequenceAsync(context.Response, originalBody, raw, "application/json", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        context.Response.ContentLength = raw.Length;
        await McpRecyclableStreams.WriteSequenceAsync(originalBody, raw, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteSseAsCanonicalJsonAsync(
        HttpResponse response,
        RecyclableMemoryStream responseBuffer,
        Stream originalBody,
        CancellationToken ct)
    {
        responseBuffer.Position = 0;
        string? jsonPayload = null;
        IAsyncEnumerator<SseItem<string>> enumerator =
            SseParser.Create(responseBuffer).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        await using (enumerator.ConfigureAwait(false))
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(enumerator.Current.Data))
                {
                    jsonPayload = enumerator.Current.Data;
                }
            }
        }

        if (jsonPayload is null)
        {
            ReadOnlySequence<byte> raw = responseBuffer.GetReadOnlySequence();
            response.ContentLength = raw.Length;
            await McpRecyclableStreams.WriteSequenceAsync(originalBody, raw, ct).ConfigureAwait(false);
            return;
        }

        byte[] payloadBytes = Encoding.UTF8.GetBytes(jsonPayload);
        await WriteCanonicalSequenceAsync(response, originalBody, new ReadOnlySequence<byte>(payloadBytes), "application/json", ct)
            .ConfigureAwait(false);
    }

    private static async Task WriteCanonicalSseAsync(
        HttpResponse response,
        RecyclableMemoryStream responseBuffer,
        Stream originalBody,
        CancellationToken ct)
    {
        responseBuffer.Position = 0;
        ArrayBufferWriter<byte> buffer = new();
        IAsyncEnumerator<SseItem<string>> enumerator =
            SseParser.Create(responseBuffer).EnumerateAsync(ct).GetAsyncEnumerator(ct);
        await using (enumerator.ConfigureAwait(false))
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                McpJsonRpcWriter.AppendSseItemUtf8(
                    buffer,
                    enumerator.Current,
                    static (utf8, dest) => TryCanonicalizeJson(new ReadOnlySequence<byte>(utf8), dest));
            }
        }

        response.ContentType = "text/event-stream";
        response.ContentLength = buffer.WrittenCount;
        await originalBody.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    private static async Task WriteCanonicalSequenceAsync(
        HttpResponse response,
        Stream originalBody,
        ReadOnlySequence<byte> raw,
        string contentType,
        CancellationToken ct)
    {
        if (McpRecyclableStreams.TryGetFirstByte(raw, out byte firstByte) && firstByte is (byte)'{' or (byte)'[')
        {
            RecyclableMemoryStream buffer = McpRecyclableStreams.Manager.GetStream("mcp.canonical");
            await using (buffer.ConfigureAwait(false))
            {
                if (TryCanonicalizeJson(raw, buffer))
                {
                    ReadOnlySequence<byte> canonical = buffer.GetReadOnlySequence();
                    response.ContentType = contentType;
                    response.ContentLength = canonical.Length;
                    await McpRecyclableStreams.WriteSequenceAsync(originalBody, canonical, ct).ConfigureAwait(false);
                    return;
                }
            }
        }

        response.ContentType = contentType;
        response.ContentLength = raw.Length;
        await McpRecyclableStreams.WriteSequenceAsync(originalBody, raw, ct).ConfigureAwait(false);
    }

    private static bool TryCanonicalizeJson(ReadOnlySequence<byte> utf8, IBufferWriter<byte> destination)
    {
        try
        {
            DeterministicSchemaWriter.WriteCanonicalUtf8(utf8, destination);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasProtocolVersionMeta(JsonElement root) =>
        root.TryGetProperty("params"u8, out JsonElement paramsProp)
        && paramsProp.ValueKind == JsonValueKind.Object
        && paramsProp.TryGetProperty("_meta"u8, out JsonElement metaProp)
        && metaProp.ValueKind == JsonValueKind.Object
        && metaProp.TryGetProperty("io.modelcontextprotocol/protocolVersion"u8, out _);

    private static void ApplyLegacyMcpHeaders(IHeaderDictionary headers, JsonElement root, string method)
    {
        headers[ProtocolVersionHeader] = WorkerMcpServer.ProtocolVersion;
        if (!headers.ContainsKey("Mcp-Method"))
        {
            headers["Mcp-Method"] = method;
        }

        if (string.Equals(method, "tools/call", StringComparison.Ordinal)
            && !headers.ContainsKey("Mcp-Name")
            && root.TryGetProperty("params"u8, out JsonElement paramsProp)
            && paramsProp.ValueKind == JsonValueKind.Object
            && paramsProp.TryGetProperty("name"u8, out JsonElement nameProp)
            && nameProp.ValueKind == JsonValueKind.String
            && nameProp.GetString() is { Length: > 0 } toolName)
        {
            headers["Mcp-Name"] = toolName;
        }
    }

    private static byte[] InjectProtocolVersionMeta(JsonElement root)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            bool wroteParams = false;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "params", StringComparison.Ordinal))
                {
                    prop.WriteTo(writer);
                    continue;
                }

                wroteParams = true;
                writer.WritePropertyName("params"u8);
                WriteParamsWithMeta(writer, prop.Value);
            }

            if (!wroteParams)
            {
                writer.WritePropertyName("params"u8);
                WriteParamsWithMeta(writer, default);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteParamsWithMeta(Utf8JsonWriter writer, JsonElement paramsElement)
    {
        writer.WriteStartObject();
        bool wroteMeta = false;
        if (paramsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in paramsElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "_meta", StringComparison.Ordinal))
                {
                    prop.WriteTo(writer);
                    continue;
                }

                wroteMeta = true;
                writer.WritePropertyName("_meta"u8);
                WriteMetaWithProtocolFields(writer, prop.Value);
            }
        }

        if (!wroteMeta)
        {
            writer.WritePropertyName("_meta"u8);
            WriteMetaWithProtocolFields(writer, default);
        }

        writer.WriteEndObject();
    }

    private static void WriteMetaWithProtocolFields(Utf8JsonWriter writer, JsonElement metaElement)
    {
        writer.WriteStartObject();
        bool hasVersion = false;
        bool hasCapabilities = false;
        if (metaElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in metaElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "io.modelcontextprotocol/protocolVersion", StringComparison.Ordinal))
                {
                    hasVersion = true;
                }
                else if (string.Equals(prop.Name, "io.modelcontextprotocol/clientCapabilities", StringComparison.Ordinal))
                {
                    hasCapabilities = true;
                }

                prop.WriteTo(writer);
            }
        }

        if (!hasVersion)
        {
            writer.WriteString("io.modelcontextprotocol/protocolVersion"u8, WorkerMcpServer.ProtocolVersion);
        }

        if (!hasCapabilities)
        {
            writer.WritePropertyName("io.modelcontextprotocol/clientCapabilities"u8);
            writer.WriteStartObject();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }
}
