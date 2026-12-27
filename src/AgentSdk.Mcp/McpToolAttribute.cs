namespace AgentSdk.Mcp;

/// <summary>
/// Declares an MCP tool method inside a <see cref="GeneratedMcpToolPackAttribute"/> class.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class McpToolAttribute : Attribute
{
    /// <summary>
    /// Initializes a new <see cref="McpToolAttribute"/>.
    /// </summary>
    /// <param name="name">Unique MCP tool name exposed to clients.</param>
    /// <param name="description">Human- and model-readable tool description.</param>
    public McpToolAttribute(string name, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        Name = name;
        Description = description;
    }

    /// <summary>Gets the unique MCP tool name.</summary>
    public string Name { get; }

    /// <summary>Gets the human- and model-readable tool description.</summary>
    public string Description { get; }

    /// <summary>Gets the optional logical tool pack name.</summary>
    public string? Pack { get; init; }
}
