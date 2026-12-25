using System.Buffers;
using System.Globalization;
using System.Text.Json;
using AgentSdk.Mcp;
using NATS.Client.Core;

namespace AgentSdk.Nats.Mcp;

/// <summary>
/// Header names, frame markers, and AOT-safe helpers used by <see cref="NatsMcpGatewayTunnel"/>
/// and <see cref="NatsMcpTunnelResponder"/> over Core NATS.
/// </summary>
public static class NatsMcpStreamChunkHeaders
{
    /// <summary>Header carrying the frame kind (<c>unary</c>, <c>chunk</c>, <c>eof</c>, or <c>error</c>).</summary>
    public const string Frame = "Mcp-Frame";

    /// <summary>Header carrying the zero-based monotonic chunk sequence number.</summary>
    public const string Seq = "Mcp-Seq";

    /// <summary>Header carrying the HTTP Content-Type header value.</summary>
    public const string ContentType = "Mcp-Content-Type";

    /// <summary>Header carrying the HTTP status code as an integer string.</summary>
    public const string StatusCode = "Mcp-Status-Code";

    /// <summary>Header carrying the HTTP method (<c>POST</c>, <c>GET</c>, or <c>DELETE</c>).</summary>
    public const string HttpMethod = "Mcp-Http-Method";

    /// <summary>Header carrying the optional HTTP query string suffix.</summary>
    public const string QueryString = "Mcp-Query-String";

    /// <summary>Header carrying the optional HTTP Accept header value.</summary>
    public const string Accept = "Mcp-Accept";

    /// <summary>Header indicating that the caller expects a chunked streaming reply via inbox.</summary>
    public const string Stream = "Mcp-Stream";

    /// <summary>Header carrying the logical upstream MCP server name.</summary>
    public const string ServerName = "Mcp-Server-Name";

    /// <summary>Header carrying an optional JSON string array of allowed tool names.</summary>
    public const string AllowTools = "Mcp-Allow-Tools";

    /// <summary>Header carrying an optional JSON string array of denied tool names.</summary>
    public const string DenyTools = "Mcp-Deny-Tools";

    /// <summary>Header carrying a redacted error description when <see cref="Frame"/> is <see cref="FrameError"/>.</summary>
    public const string Error = "Mcp-Error";

    /// <summary>Frame marker for a single unary request/reply response.</summary>
    public const string FrameUnary = "unary";

    /// <summary>Frame marker for a streaming response chunk.</summary>
    public const string FrameChunk = "chunk";

    /// <summary>Frame marker sent with the empty-payload EOF sentinel terminating a stream.</summary>
    public const string FrameEof = "eof";

    /// <summary>Frame marker indicating a terminal tunnel or upstream error.</summary>
    public const string FrameError = "error";

    /// <summary>Bytes reserved for NATS protocol envelope and headers when clamping chunk sizes.</summary>
    public const int HeaderReserveBytes = 8 * 1024;

    /// <summary>Minimum allowed clamped payload ceiling in bytes when the broker reports a valid limit.</summary>
    private const int MinClampedBytes = 1024;

    /// <summary>
    /// Clamps <paramref name="configuredMaxBytes"/> to fit inside the connected NATS server's
    /// advertised <c>MaxPayload</c> minus header reserve bytes.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="configuredMaxBytes">Requested maximum payload or chunk size in bytes.</param>
    /// <returns>The effective clamped byte cap.</returns>
    public static int ClampMaxPayload(INatsConnection connection, int configuredMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(configuredMaxBytes);

        int serverMax = connection.ServerInfo?.MaxPayload ?? 0;
        if (serverMax <= 0)
        {
            return configuredMaxBytes;
        }

        int usable = Math.Max(MinClampedBytes, serverMax - HeaderReserveBytes);
        return Math.Min(configuredMaxBytes, usable);
    }

    /// <summary>
    /// Writes caller-side <see cref="McpGatewayFilter"/> allow/deny lists onto <paramref name="headers"/>
    /// using AOT-safe <see cref="Utf8JsonWriter"/> encoding.
    /// </summary>
    /// <param name="headers">Target NATS headers.</param>
    /// <param name="filter">Optional tool filter to encode.</param>
    public static void ApplyFilterHeaders(NatsHeaders headers, McpGatewayFilter? filter)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (filter is null)
        {
            return;
        }

        string? allowJson = SerializeToolSet(filter.AllowTools);
        if (allowJson is not null)
        {
            headers[AllowTools] = allowJson;
        }

        string? denyJson = SerializeToolSet(filter.DenyTools);
        if (denyJson is not null)
        {
            headers[DenyTools] = denyJson;
        }
    }

    /// <summary>
    /// Reads an optional <see cref="McpGatewayFilter"/> from incoming NATS headers.
    /// </summary>
    /// <param name="headers">Incoming NATS headers, or <see langword="null"/>.</param>
    /// <returns>The reconstructed filter, or <see langword="null"/> if neither header was present.</returns>
    public static McpGatewayFilter? ReadFilterHeaders(NatsHeaders? headers)
    {
        if (headers is null)
        {
            return null;
        }

        IReadOnlySet<string>? allow = TryGetStringHeader(headers, AllowTools, out string? allowJson)
            ? DeserializeToolSet(allowJson)
            : null;
        IReadOnlySet<string>? deny = TryGetStringHeader(headers, DenyTools, out string? denyJson)
            ? DeserializeToolSet(denyJson)
            : null;

        if (allow is null && deny is null)
        {
            return null;
        }

        return new McpGatewayFilter
        {
            AllowTools = allow,
            DenyTools = deny,
        };
    }

    /// <summary>
    /// Attempts to read the last string value of <paramref name="headerName"/>.
    /// </summary>
    public static bool TryGetStringHeader(NatsHeaders? headers, string headerName, out string? value)
    {
        if (headers is not null && headers.TryGetLastValue(headerName, out string? raw) && raw is not null)
        {
            value = raw;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Attempts to read and parse an invariant integer header value.
    /// </summary>
    public static bool TryGetIntHeader(NatsHeaders? headers, string headerName, out int value)
    {
        if (TryGetStringHeader(headers, headerName, out string? raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Serializes a tool name set into a deterministic UTF-8 JSON array string without reflection.
    /// </summary>
    public static string? SerializeToolSet(IReadOnlySet<string>? tools)
    {
        if (tools is null)
        {
            return null;
        }

        string[] sorted = tools.ToArray();
        Array.Sort(sorted, StringComparer.Ordinal);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartArray();
            foreach (string tool in sorted)
            {
                writer.WriteStringValue(tool);
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Deserializes a JSON array string produced by <see cref="SerializeToolSet"/> without reflection.
    /// </summary>
    public static IReadOnlySet<string>? DeserializeToolSet(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            HashSet<string> result = new(StringComparer.Ordinal);
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name)
                {
                    result.Add(name);
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
