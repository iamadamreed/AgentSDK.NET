namespace AgentSdk.Mcp;

/// <summary>
/// Supplies JSON Schema metadata and validation constraints for an MCP tool parameter.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class McpToolParamAttribute : Attribute
{
    /// <summary>Gets the optional JSON property name override (defaults to the C# parameter name).</summary>
    public string? Name { get; init; }

    /// <summary>Gets the optional JSON Schema description for this parameter.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the optional inclusive minimum value for integer parameters (<see cref="int.MinValue"/> means unset).</summary>
    public int Minimum { get; init; } = int.MinValue;

    /// <summary>Gets the optional inclusive maximum value for integer parameters (<see cref="int.MaxValue"/> means unset).</summary>
    public int Maximum { get; init; } = int.MaxValue;

    /// <summary>Gets the optional allowed string enum values for this parameter.</summary>
#pragma warning disable CA1819 // Attribute properties require array types in C#.
    public string[]? AllowedValues { get; init; }
#pragma warning restore CA1819
}
