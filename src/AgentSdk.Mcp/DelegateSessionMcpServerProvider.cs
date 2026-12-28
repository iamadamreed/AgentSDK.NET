using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Mcp;

/// <summary>
/// Adapts a delegate into an <see cref="ISessionMcpServerProvider"/>.
/// </summary>
public sealed class DelegateSessionMcpServerProvider : ISessionMcpServerProvider
{
    private readonly Func<SessionId, AgentSessionOptions, CancellationToken, ValueTask<IReadOnlyList<NamedCustomMcpServer>>> _resolver;

    /// <summary>
    /// Initializes a new instance of <see cref="DelegateSessionMcpServerProvider"/>.
    /// </summary>
    /// <param name="resolver">Asynchronous resolver returning named custom MCP servers for a session.</param>
    public DelegateSessionMcpServerProvider(
        Func<SessionId, AgentSessionOptions, CancellationToken, ValueTask<IReadOnlyList<NamedCustomMcpServer>>> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _resolver = resolver;
    }

    /// <summary>
    /// Creates a <see cref="DelegateSessionMcpServerProvider"/> from a synchronous resolver delegate.
    /// </summary>
    /// <param name="resolver">Synchronous resolver returning named custom MCP servers for a session.</param>
    /// <returns>A new provider wrapping <paramref name="resolver"/>.</returns>
    public static DelegateSessionMcpServerProvider FromSync(
        Func<SessionId, AgentSessionOptions, IReadOnlyList<NamedCustomMcpServer>> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return new DelegateSessionMcpServerProvider(
            (sessionId, options, _) => ValueTask.FromResult(resolver(sessionId, options)));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<NamedCustomMcpServer>> GetServersAsync(
        SessionId sessionId,
        AgentSessionOptions options,
        CancellationToken ct = default) =>
        _resolver(sessionId, options, ct);
}
