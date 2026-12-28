using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Represents a single multimodal content block returned by an MCP tool.
/// </summary>
/// <param name="Base64Data">Base64-encoded payload for image blocks.</param>
/// <param name="Kind">Kind of payload carried by this block.</param>
/// <param name="MimeType">MIME type for binary/image blocks (for example <c>"image/png"</c>).</param>
/// <param name="Text">Text or JSON payload for text blocks.</param>
public sealed record McpContentBlock(
    [property: JsonPropertyOrder(0)] string? Base64Data,
    [property: JsonPropertyOrder(1)] McpContentKind Kind,
    [property: JsonPropertyOrder(2)] string? MimeType,
    [property: JsonPropertyOrder(3)] string? Text)
{
    /// <summary>
    /// Creates a text content block.
    /// </summary>
    /// <param name="text">Text or JSON payload.</param>
    /// <returns>A new text <see cref="McpContentBlock"/>.</returns>
    public static McpContentBlock FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new McpContentBlock(Base64Data: null, Kind: McpContentKind.Text, MimeType: null, Text: text);
    }

    /// <summary>
    /// Creates an image content block from raw image bytes.
    /// </summary>
    /// <param name="bytes">Raw encoded image bytes.</param>
    /// <param name="mimeType">MIME type of the image (for example <c>"image/png"</c>).</param>
    /// <returns>A new image <see cref="McpContentBlock"/>.</returns>
    public static McpContentBlock FromImage(ReadOnlySpan<byte> bytes, string mimeType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);
        if (bytes.IsEmpty)
        {
            throw new ArgumentException("Image payload cannot be empty.", nameof(bytes));
        }

        return new McpContentBlock(
            Base64Data: Convert.ToBase64String(bytes),
            Kind: McpContentKind.Image,
            MimeType: mimeType,
            Text: null);
    }

    /// <summary>
    /// Creates an image content block from a raw image byte array.
    /// </summary>
    /// <param name="bytes">Raw encoded image bytes.</param>
    /// <param name="mimeType">MIME type of the image (for example <c>"image/png"</c>).</param>
    /// <returns>A new image <see cref="McpContentBlock"/>.</returns>
    public static McpContentBlock FromImage(byte[] bytes, string mimeType)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return FromImage(bytes.AsSpan(), mimeType);
    }

    /// <summary>
    /// Creates an image content block from a pre-encoded base64 string.
    /// </summary>
    /// <param name="base64Data">Base64-encoded image bytes.</param>
    /// <param name="mimeType">MIME type of the image (for example <c>"image/png"</c>).</param>
    /// <returns>A new image <see cref="McpContentBlock"/>.</returns>
    public static McpContentBlock FromImageBase64(string base64Data, string mimeType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(base64Data);
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);

        return new McpContentBlock(
            Base64Data: base64Data,
            Kind: McpContentKind.Image,
            MimeType: mimeType,
            Text: null);
    }
}
