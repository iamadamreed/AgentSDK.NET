using System.Buffers;
using System.Net.ServerSentEvents;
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
        RecyclableMemoryStream requestStream,
        out bool isLegacyInitialize,
        out string? initIdRawJson,
        out RecyclableMemoryStream? adaptedRequestStream)
    {
        isLegacyInitialize = false;
        initIdRawJson = null;
        adaptedRequestStream = null;

        if (context.Request.Headers.ContainsKey(ProtocolVersionHeader))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestStream.GetReadOnlySequence());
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
            adaptedRequestStream = InjectProtocolVersionMeta(root);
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
        RecyclableMemoryStream buffer = McpRecyclableStreams.Manager.GetStream("mcp.legacy_init");
        await using (buffer.ConfigureAwait(false))
        {
            WriteLegacyInitializePayload(buffer, idRawJson);
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers[ProtocolVersionHeader] = WorkerMcpServer.ProtocolVersion;
            response.ContentType = "application/json";
            response.ContentLength = buffer.Length;
            await McpRecyclableStreams.WriteSequenceAsync(response.Body, buffer.GetReadOnlySequence(), ct)
                .ConfigureAwait(false);
        }
    }

    private static void WriteLegacyInitializePayload(RecyclableMemoryStream buffer, string idRawJson)
    {
        Utf8JsonWriter writer = McpRecyclableStreams.RentWriter(buffer);
        try
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id"u8);
            writer.WriteRawValue(idRawJson);
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("result"u8);
            writer.WriteRawValue(LegacyInitResultJson);
            writer.WriteEndObject();
            writer.Flush();
        }
        finally
        {
            McpRecyclableStreams.ReturnWriter(writer);
        }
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
        RecyclableMemoryStream payloadStream = McpRecyclableStreams.Manager.GetStream("mcp.sse.payload");
        await using (payloadStream.ConfigureAwait(false))
        {
            bool hasPayload = false;
            SseParser<bool> parser = SseParser.Create(responseBuffer, (_, data) =>
            {
                if (!data.TrimStart(" \t\r\n"u8).IsEmpty)
                {
                    payloadStream.Position = 0;
                    payloadStream.SetLength(0);
                    payloadStream.Write(data);
                    hasPayload = true;
                    return true;
                }

                return false;
            });

            IAsyncEnumerator<SseItem<bool>> enumerator = parser.EnumerateAsync(ct).GetAsyncEnumerator(ct);
            await using (enumerator.ConfigureAwait(false))
            {
                while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                }
            }

            if (!hasPayload)
            {
                ReadOnlySequence<byte> raw = responseBuffer.GetReadOnlySequence();
                response.ContentLength = raw.Length;
                await McpRecyclableStreams.WriteSequenceAsync(originalBody, raw, ct).ConfigureAwait(false);
                return;
            }

            await WriteCanonicalSequenceAsync(
                response, originalBody, payloadStream.GetReadOnlySequence(), "application/json", ct)
                .ConfigureAwait(false);
        }
    }

    private static async Task WriteCanonicalSseAsync(
        HttpResponse response,
        RecyclableMemoryStream responseBuffer,
        Stream originalBody,
        CancellationToken ct)
    {
        responseBuffer.Position = 0;
        RecyclableMemoryStream dataScratch = McpRecyclableStreams.Manager.GetStream("mcp.sse.data");
        await using (dataScratch.ConfigureAwait(false))
        {
            RecyclableMemoryStream output = McpRecyclableStreams.Manager.GetStream("mcp.sse.out");
            await using (output.ConfigureAwait(false))
            {
                SseParser<bool> parser = SseParser.Create(responseBuffer, (_, data) =>
                {
                    dataScratch.Position = 0;
                    dataScratch.SetLength(0);
                    ReadOnlySpan<byte> trimmed = data.TrimStart(" \t\r\n"u8);
                    if (!trimmed.IsEmpty
                        && trimmed[0] is (byte)'{' or (byte)'['
                        && TryCanonicalizeJson(trimmed, dataScratch))
                    {
                        return true;
                    }

                    dataScratch.Write(data);
                    return false;
                });

                IAsyncEnumerator<SseItem<bool>> enumerator = parser.EnumerateAsync(ct).GetAsyncEnumerator(ct);
                await using (enumerator.ConfigureAwait(false))
                {
                    while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        McpJsonRpcWriter.AppendSseItemUtf8(
                            output,
                            enumerator.Current.EventType,
                            enumerator.Current.EventId,
                            dataScratch.GetReadOnlySequence());
                    }
                }

                ReadOnlySequence<byte> outSeq = output.GetReadOnlySequence();
                response.ContentType = "text/event-stream";
                response.ContentLength = outSeq.Length;
                await McpRecyclableStreams.WriteSequenceAsync(originalBody, outSeq, ct).ConfigureAwait(false);
            }
        }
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

    private static bool TryCanonicalizeJson(ReadOnlySpan<byte> utf8, IBufferWriter<byte> destination)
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

    private static RecyclableMemoryStream InjectProtocolVersionMeta(JsonElement root)
    {
        RecyclableMemoryStream buffer = McpRecyclableStreams.Manager.GetStream("mcp.legacy_meta");
        Utf8JsonWriter writer = McpRecyclableStreams.RentWriter(buffer);
        try
        {
            writer.WriteStartObject();
            bool wroteParams = false;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!prop.NameEquals("params"u8))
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
            writer.Flush();
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
        finally
        {
            McpRecyclableStreams.ReturnWriter(writer);
        }

        buffer.Position = 0;
        return buffer;
    }

    private static void WriteParamsWithMeta(Utf8JsonWriter writer, JsonElement paramsElement)
    {
        writer.WriteStartObject();
        bool wroteMeta = false;
        if (paramsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in paramsElement.EnumerateObject())
            {
                if (!prop.NameEquals("_meta"u8))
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
                if (prop.NameEquals("io.modelcontextprotocol/protocolVersion"u8))
                {
                    hasVersion = true;
                }
                else if (prop.NameEquals("io.modelcontextprotocol/clientCapabilities"u8))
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
