using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Registers a session's scoped MCP tool packs, upstream gateway routes, custom tools, and optional handler overrides.
/// </summary>
public sealed record SessionCapabilityRegistration
{
    private static readonly IReadOnlySet<string> EmptyToolPacks = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Session identifier bound to the issued capability token.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Optional logical run identifier used for artifact scoping.</summary>
    public RunId? RunId { get; init; }

    /// <summary>Optional canonical agent package slug associated with the session.</summary>
    public string? AgentSlug { get; init; }

    /// <summary>Set of granted built-in or custom tool pack names (for example <c>"collaboration"</c>, <c>"artifacts"</c>, <c>"custom"</c>).</summary>
    public IReadOnlySet<string> GrantedToolPacks { get; init; } = EmptyToolPacks;

    /// <summary>Upstream external MCP servers exposed through <c>/mcp-gateway/{token}/{serverName}</c>.</summary>
    public IReadOnlyList<McpGatewayUpstream> UpstreamServers { get; init; } = [];

    /// <summary>Host-application custom tools available when <c>"custom"</c> is present in <see cref="GrantedToolPacks"/>.</summary>
    public IReadOnlyList<ICustomMcpTool> CustomTools { get; init; } = [];

    /// <summary>Named per-session custom MCP servers exposed through <c>/mcp-custom/{token}/{serverName}</c>.</summary>
    public IReadOnlyList<NamedCustomMcpServer> CustomServers { get; init; } = [];

    /// <summary>Optional per-session collaboration handler overriding the server-level handler.</summary>
    public ICollaborationBusHandler? CollaborationHandler { get; init; }

    /// <summary>Optional per-session subagent handler overriding the server-level handler.</summary>
    public ISubagentBusHandler? SubagentHandler { get; init; }

    /// <summary>Optional per-session human gate handler overriding the server-level handler.</summary>
    public IHumanGateBusHandler? HumanGateHandler { get; init; }

    /// <summary>Optional per-session Behavior Tree decision handler overriding the server-level handler.</summary>
    public IBehaviorDecisionHandler? BehaviorHandler { get; init; }

    /// <summary>Optional per-session artifact store overriding the server-level store.</summary>
    public IArtifactStore? ArtifactStore { get; init; }
}
