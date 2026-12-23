using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Defines a host-application custom MCP tool executed inside the worker or gateway process.
/// </summary>
public interface ICustomMcpTool
{
    /// <summary>Unique tool name exposed to the model when the <c>custom</c> tool pack is granted.</summary>
    string Name { get; }

    /// <summary>Human- and model-readable description of the tool.</summary>
    string Description { get; }

    /// <summary>JSON Schema describing the tool's input object.</summary>
    string InputSchemaJson { get; }

    /// <summary>
    /// Executes the custom tool on behalf of <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="argumentsJson">Raw JSON object string containing tool arguments.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tool execution result.</returns>
    Task<McpToolCallResult> ExecuteAsync(
        SessionId sessionId,
        string argumentsJson,
        CancellationToken ct = default);
}
