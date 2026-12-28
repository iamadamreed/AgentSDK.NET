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

    /// <summary>Gets an optional human-readable title for the tool.</summary>
    public string? Title { get; init; }

    /// <summary>Gets a value indicating whether the tool does not modify its environment.</summary>
    public bool ReadOnlyHint { get; init; }

    /// <summary>Gets a value indicating whether the tool can perform destructive updates to its environment.</summary>
    public bool DestructiveHint { get; init; }

    /// <summary>Gets a value indicating whether repeated calls with the same arguments have no additional effect.</summary>
    public bool IdempotentHint { get; init; }

    /// <summary>Gets a value indicating whether the tool can interact with external entities outside a closed environment.</summary>
    public bool OpenWorldHint { get; init; }
}
