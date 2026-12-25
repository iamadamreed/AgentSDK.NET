namespace AgentSdk.Mcp;

/// <summary>
/// Exposes a diagnostics snapshot describing active MCP server state and registered upstream routes.
/// </summary>
public interface IMcpStatusProvider
{
    /// <summary>
    /// Captures the current <see cref="McpStatusSnapshot"/>.
    /// </summary>
    /// <returns>The current MCP diagnostics snapshot.</returns>
    McpStatusSnapshot GetStatus();
}
