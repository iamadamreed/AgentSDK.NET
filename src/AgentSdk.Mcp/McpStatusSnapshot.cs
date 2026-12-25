namespace AgentSdk.Mcp;

/// <summary>
/// Diagnostics snapshot describing active MCP server registrations and gateway health.
/// </summary>
/// <param name="IsRunning">Whether the loopback MCP HTTP server is currently running.</param>
/// <param name="ProtocolVersion">Supported MCP protocol version string.</param>
/// <param name="ActiveSessionCount">Count of active capability-token registrations.</param>
/// <param name="RegisteredUpstreamNames">Logical upstream gateway server names currently bound.</param>
public sealed record McpStatusSnapshot(
    bool IsRunning,
    string ProtocolVersion,
    int ActiveSessionCount,
    IReadOnlyList<string> RegisteredUpstreamNames);
