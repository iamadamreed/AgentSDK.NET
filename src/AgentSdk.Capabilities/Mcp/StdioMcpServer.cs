namespace AgentSdk.Capabilities.Mcp;

/// <summary>
/// Canonical MCP server launched as a local stdio child process.
/// </summary>
public sealed record StdioMcpServer : CanonicalMcpServer
{
    /// <summary>Gets the executable command name or path.</summary>
    public required string Command { get; init; }

    /// <summary>Gets command-line arguments passed to the server process.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Gets non-secret environment variables passed to the server process.</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
}
