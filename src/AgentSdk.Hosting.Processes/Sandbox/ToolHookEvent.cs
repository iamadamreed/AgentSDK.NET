namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Represents a tool lifecycle hook event exchanged with <see cref="UnixSocketToolHookShim"/> over an <c>AF_UNIX</c> socket.
/// </summary>
/// <param name="EventType">Hook event type (<see cref="PreToolUse"/>, <see cref="PostToolUse"/>, or <see cref="PostToolBatch"/>).</param>
/// <param name="ToolName">Optional provider-native tool name associated with the event.</param>
/// <param name="ToolCallId">Optional correlation identifier for the tool invocation.</param>
/// <param name="InputJson">Optional raw JSON string of tool input arguments.</param>
/// <param name="OutputJson">Optional raw JSON string of tool output payload.</param>
public sealed record ToolHookEvent(
    string EventType,
    string? ToolName = null,
    string? ToolCallId = null,
    string? InputJson = null,
    string? OutputJson = null)
{
    /// <summary>Hook event raised before a tool executes.</summary>
    public const string PreToolUse = "PreToolUse";

    /// <summary>Hook event raised after a single tool executes.</summary>
    public const string PostToolUse = "PostToolUse";

    /// <summary>Hook event raised after a batch of tools completes.</summary>
    public const string PostToolBatch = "PostToolBatch";
}
