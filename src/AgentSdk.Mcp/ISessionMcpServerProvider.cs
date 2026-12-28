using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Mcp;

/// <summary>
/// Resolves per-session named custom MCP servers mounted at <c>/mcp-custom/{token}/{serverName}</c>.
/// </summary>
public interface ISessionMcpServerProvider
{
    /// <summary>
    /// Returns named custom MCP servers to mount for the specified session.
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <param name="options">The session creation options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The named custom MCP servers to expose for the session.</returns>
    ValueTask<IReadOnlyList<NamedCustomMcpServer>> GetServersAsync(
        SessionId sessionId,
        AgentSessionOptions options,
        CancellationToken ct = default);
}
