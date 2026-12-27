namespace AgentSdk.Mcp;

/// <summary>
/// Header fields extracted from an incoming JSON-RPC MCP request without allocating a DOM tree.
/// </summary>
/// <param name="IsValid">Whether the payload parsed as a valid JSON-RPC object (or represents a non-POST request).</param>
/// <param name="Method">Value of the top-level <c>method</c> string property, if present.</param>
/// <param name="IdRawJson">Exact raw JSON token of the top-level <c>id</c> property (including quotes for strings), if present.</param>
/// <param name="ToolName">Value of <c>params.name</c> when <paramref name="Method"/> is <c>"tools/call"</c>, otherwise <see langword="null"/>.</param>
public readonly record struct ParsedMcpRpcRequest(
    bool IsValid,
    string? Method,
    string? IdRawJson,
    string? ToolName)
{
    /// <summary>Represents a malformed or non-object JSON-RPC request payload.</summary>
    public static ParsedMcpRpcRequest Invalid => new(false, null, null, null);

    /// <summary>Represents a non-POST HTTP request that requires no JSON-RPC body parsing.</summary>
    public static ParsedMcpRpcRequest NonPost => new(true, null, null, null);

    /// <summary>Gets a value indicating whether the request method is <c>"tools/list"</c>.</summary>
    public bool IsToolsList => string.Equals(Method, "tools/list", StringComparison.Ordinal);
}
