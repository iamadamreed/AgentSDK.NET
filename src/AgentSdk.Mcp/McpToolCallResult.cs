using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>
/// Represents the result returned from executing an MCP tool.
/// </summary>
/// <param name="Content">Text or JSON content emitted to the calling model.</param>
/// <param name="IsError">Indicates whether tool execution failed.</param>
public sealed record McpToolCallResult(
    [property: JsonPropertyOrder(0)] string Content,
    [property: JsonPropertyOrder(1)] bool IsError = false)
{
    /// <summary>
    /// Creates a plain-text or JSON tool result.
    /// </summary>
    /// <param name="text">Result text payload.</param>
    /// <param name="isError">Indicates whether tool execution failed.</param>
    /// <returns>A new <see cref="McpToolCallResult"/>.</returns>
    public static McpToolCallResult Text(string text, bool isError = false) => new(text, isError);
}
