namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Transport protocol for attaching an MCP server to a harness session.
/// </summary>
public enum McpTransportKind
{
    /// <summary>Local stdio child process MCP transport.</summary>
    Stdio = 1,
    /// <summary>Stateless Streamable HTTP MCP transport.</summary>
    StreamableHttp = 2,
    /// <summary>Legacy Server-Sent Events MCP transport.</summary>
    LegacySse = 3,
}
