using System.Text.Json;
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

    /// <summary>Optional behavioral hints and display metadata advertised via <c>tools/list</c>.</summary>
    McpToolAnnotations? Annotations => null;

    /// <summary>
    /// Executes the custom tool on behalf of <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="argumentsJson">Raw JSON object string containing tool arguments.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tool execution result.</returns>
#pragma warning disable RS0027 // Unshipped API: optional CancellationToken remains on the string overload alongside the pre-parsed dictionary overload.
    Task<McpToolCallResult> ExecuteAsync(
        SessionId sessionId,
        string argumentsJson,
        CancellationToken ct = default);
#pragma warning restore RS0027

    /// <summary>
    /// Executes the custom tool directly from pre-parsed <paramref name="arguments"/>, avoiding
    /// re-serialization and re-parsing when implemented by source-generated or custom tool adapters.
    /// </summary>
    /// <param name="sessionId">Calling session identifier.</param>
    /// <param name="arguments">Pre-parsed tool arguments keyed by parameter name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The tool execution result.</returns>
    Task<McpToolCallResult> ExecuteAsync(
        SessionId sessionId,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct) =>
        ExecuteAsync(sessionId, WorkerToolPackDispatcher.SerializeArguments(arguments), ct);
}
