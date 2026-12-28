using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Loopback endpoint binding issued when a session is registered with <see cref="WorkerMcpServer"/>.
/// </summary>
/// <param name="Token">Opaque 256-bit base64url capability token scoped to the session.</param>
/// <param name="SessionId">Registered session identifier.</param>
/// <param name="WorkerMcpUri">Loopback URI for the built-in and custom tool pack MCP endpoint.</param>
/// <param name="GatewayUris">Map of upstream server name to its loopback gateway proxy URI.</param>
public sealed record SessionMcpBinding(
    string Token,
    SessionId SessionId,
    Uri WorkerMcpUri,
    IReadOnlyDictionary<string, Uri> GatewayUris)
{
    private static readonly IReadOnlyDictionary<string, Uri> EmptyCustomServerUris =
        new Dictionary<string, Uri>(StringComparer.Ordinal);

    /// <summary>Map of named custom server name to its loopback endpoint URI.</summary>
    public IReadOnlyDictionary<string, Uri> CustomServerUris { get; init; } = EmptyCustomServerUris;
}
