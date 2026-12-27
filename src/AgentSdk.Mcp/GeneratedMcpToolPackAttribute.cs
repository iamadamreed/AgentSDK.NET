namespace AgentSdk.Mcp;

/// <summary>
/// Marks a <see langword="partial"/> class as a compile-time generated MCP tool pack.
/// The <c>AgentSdk.Mcp.SourceGenerator</c> emits canonical JSON Schemas, zero-reflection
/// argument binders, and <see cref="ICustomMcpTool"/> adapters for annotated methods.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class GeneratedMcpToolPackAttribute : Attribute
{
}
