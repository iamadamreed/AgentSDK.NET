using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Represents the result returned from executing an MCP tool.
/// </summary>
/// <param name="Content">Text or JSON content emitted to the calling model.</param>
/// <param name="IsError">Indicates whether tool execution failed.</param>
public sealed record McpToolCallResult(
    [property: JsonPropertyOrder(1)] string Content,
    [property: JsonPropertyOrder(2)] bool IsError = false)
{
    /// <summary>
    /// Optional ordered multimodal content blocks returned by the tool.
    /// When <see langword="null"/> or empty, <see cref="Content"/> is emitted as a single text block.
    /// </summary>
    [property: JsonPropertyOrder(0)]
    public IReadOnlyList<McpContentBlock>? Blocks { get; init; }

    /// <summary>
    /// Creates a plain-text or JSON tool result.
    /// </summary>
    /// <param name="text">Result text payload.</param>
    /// <param name="isError">Indicates whether tool execution failed.</param>
    /// <returns>A new <see cref="McpToolCallResult"/>.</returns>
    public static McpToolCallResult Text(string text, bool isError = false) => new(text, isError);

    /// <summary>
    /// Creates a multimodal image tool result from raw encoded image bytes.
    /// </summary>
    /// <param name="bytes">Raw encoded image bytes.</param>
    /// <param name="mimeType">MIME type of the image (for example <c>"image/png"</c>).</param>
    /// <param name="captionText">Optional caption text block emitted before the image.</param>
    /// <param name="isError">Indicates whether tool execution failed.</param>
    /// <returns>A new <see cref="McpToolCallResult"/>.</returns>
    public static McpToolCallResult Image(
        ReadOnlySpan<byte> bytes,
        string mimeType,
        string? captionText = null,
        bool isError = false)
    {
        McpContentBlock imageBlock = McpContentBlock.FromImage(bytes, mimeType);
        return CreateImageResult(imageBlock, captionText, isError);
    }

    /// <summary>
    /// Creates a multimodal image tool result from pre-encoded base64 image data.
    /// </summary>
    /// <param name="base64Data">Base64-encoded image bytes.</param>
    /// <param name="mimeType">MIME type of the image (for example <c>"image/png"</c>).</param>
    /// <param name="captionText">Optional caption text block emitted before the image.</param>
    /// <param name="isError">Indicates whether tool execution failed.</param>
    /// <returns>A new <see cref="McpToolCallResult"/>.</returns>
    public static McpToolCallResult ImageBase64(
        string base64Data,
        string mimeType,
        string? captionText = null,
        bool isError = false)
    {
        McpContentBlock imageBlock = McpContentBlock.FromImageBase64(base64Data, mimeType);
        return CreateImageResult(imageBlock, captionText, isError);
    }

    /// <summary>
    /// Creates a tool result from an explicit sequence of multimodal content blocks.
    /// </summary>
    /// <param name="blocks">Ordered content blocks to return.</param>
    /// <param name="isError">Indicates whether tool execution failed.</param>
    /// <returns>A new <see cref="McpToolCallResult"/>.</returns>
    public static McpToolCallResult FromBlocks(IReadOnlyList<McpContentBlock> blocks, bool isError = false)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        string content = ExtractFallbackText(blocks);
        return new McpToolCallResult(content, isError) { Blocks = blocks };
    }

    private static McpToolCallResult CreateImageResult(McpContentBlock imageBlock, string? captionText, bool isError)
    {
        if (captionText is null)
        {
            return new McpToolCallResult(string.Empty, isError) { Blocks = [imageBlock] };
        }

        return new McpToolCallResult(captionText, isError)
        {
            Blocks = [McpContentBlock.FromText(captionText), imageBlock],
        };
    }

    private static string ExtractFallbackText(IReadOnlyList<McpContentBlock> blocks)
    {
        string? firstText = null;
        System.Text.StringBuilder? combined = null;

        for (int i = 0; i < blocks.Count; i++)
        {
            McpContentBlock block = blocks[i];
            if (block.Kind != McpContentKind.Text || block.Text is null)
            {
                continue;
            }

            if (firstText is null)
            {
                firstText = block.Text;
            }
            else
            {
                combined ??= new System.Text.StringBuilder(firstText);
                combined.Append('\n').Append(block.Text);
            }
        }

        return combined?.ToString() ?? firstText ?? string.Empty;
    }
}
