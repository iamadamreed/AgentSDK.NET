namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records a durable transcript item (user text, assistant text, thinking, tool call, or tool result).
/// </summary>
public sealed record TranscriptItemEvent : AgentEvent
{
    /// <summary>Gets the item identifier within the session.</summary>
    public required string ItemId { get; init; }

    /// <summary>Gets the item kind (<c>"user"</c>, <c>"assistant_text"</c>, <c>"thinking"</c>, <c>"tool_call"</c>, or <c>"tool_result"</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets a value indicating whether the item payload is complete.</summary>
    public required bool IsCompleted { get; init; }

    /// <summary>Gets the optional text body.</summary>
    public string? Text { get; init; }

    /// <summary>Gets the optional tool name.</summary>
    public string? ToolName { get; init; }

    /// <summary>Gets the optional JSON tool input payload.</summary>
    public string? ToolInputJson { get; init; }

    /// <summary>Gets a value indicating whether a tool result represents an error.</summary>
    public bool IsError { get; init; }

    /// <summary>Gets the optional tool call correlation identifier.</summary>
    public string? ToolCallId { get; init; }
}
