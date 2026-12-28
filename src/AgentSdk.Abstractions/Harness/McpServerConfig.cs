namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Resolved MCP endpoint attached directly to a harness session launch.
/// </summary>
public sealed record McpServerConfig
{
    /// <summary>Gets the logical MCP server name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the transport protocol.</summary>
    public required McpTransportKind Transport { get; init; }

    /// <summary>Gets the HTTP/SSE endpoint URI when applicable.</summary>
    public Uri? Endpoint { get; init; }

    /// <summary>Gets the executable path for stdio MCP servers.</summary>
    public string? Command { get; init; }

    /// <summary>Gets command-line arguments for stdio MCP servers.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Gets non-secret environment variables for stdio MCP servers.</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets non-secret static HTTP headers.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether providers supporting deferred tool search should eagerly load this server's tools.</summary>
    public bool AlwaysLoad { get; init; }
}
