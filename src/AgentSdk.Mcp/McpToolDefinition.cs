namespace AgentSdk.Mcp;

/// <summary>
/// Describes an MCP tool exposed by the worker collaboration server or an upstream gateway.
/// </summary>
/// <param name="Name">Unique tool identifier.</param>
/// <param name="Description">Human- and model-readable tool description.</param>
/// <param name="InputSchemaJson">JSON Schema describing the tool input object.</param>
public sealed record McpToolDefinition(
    string Name,
    string Description,
    string InputSchemaJson);
