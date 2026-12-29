using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Mcp;
using AgentSdk.Session.Storage;

namespace AgentSdk.Session;

/// <summary>
/// Configuration options for <see cref="DirectAgentClient"/>.
/// </summary>
public sealed class DirectAgentClientOptions
{
    /// <summary>Gets or sets the capability registry supplying agents, skills, and MCP servers.</summary>
    public ICapabilityRegistry? CapabilityRegistry { get; init; }

    /// <summary>Gets or sets the bundle materializer isolating per-session config directories.</summary>
    public IBundleMaterializer? BundleMaterializer { get; init; }

    /// <summary>Gets or sets the optional embedded worker HTTP MCP server.</summary>
    public WorkerMcpServer? McpServer { get; init; }

    /// <summary>Gets or sets the process host managing CLI process execution.</summary>
    public IProcessHost? ProcessHost { get; init; }

    /// <summary>Gets or sets the registered harness drivers.</summary>
    public IReadOnlyList<IHarnessDriver> Drivers { get; init; } = [];

    /// <summary>Gets or sets the durable session event journal.</summary>
    public ISessionJournal? Journal { get; init; }

    /// <summary>Gets or sets the session snapshot registry.</summary>
    public ISessionRegistry? Registry { get; init; }

    /// <summary>Gets or sets the shared run artifact store.</summary>
    public IArtifactStore? ArtifactStore { get; init; }

    /// <summary>Gets or sets the optional tool policy compiler.</summary>
    public IToolPolicyCompiler? ToolPolicyCompiler { get; init; }

    /// <summary>Gets or sets the time provider used for timestamps and idle sleep timers.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Gets or sets the root directory where isolated per-session bundles and temp directories are created.</summary>
    public string? SessionStateRootDirectory { get; init; }

    /// <summary>Gets or sets the default working directory used when attaching sessions or spawning subagents without an explicit path.</summary>
    public string? DefaultWorkingDirectory { get; init; }

    /// <summary>Gets or sets the default idle sleep timeout applied when sessions do not specify one.</summary>
    public TimeSpan? DefaultIdleSleepTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets the optional crash-loop circuit breaker protecting session and provider process launches.</summary>
    public ICrashLoopBreaker? CrashLoopBreaker { get; init; }

    /// <summary>Gets or sets the optional host admission controller gating supervised process launches.</summary>
    public IHostAdmissionController? AdmissionController { get; init; }

    /// <summary>Gets or sets the optional account credential store used to resolve per-account authentication material.</summary>
    public IAccountCredentialStore? AccountCredentialStore { get; init; }

    /// <summary>Gets or sets the optional single-flight OAuth refresh coordinator used to commit rotated auth files.</summary>
    public IOAuthRefreshCoordinator? OAuthRefreshCoordinator { get; init; }

    /// <summary>Gets or sets the optional multi-account pool coordinating leases, quotas, and cooldowns.</summary>
    public IAccountPool? AccountPool { get; init; }

    /// <summary>Gets or sets a value indicating whether resuming a parked session may switch to another account if the sticky account is unavailable.</summary>
    public bool AllowAccountSwitchOnResume { get; init; }

    /// <summary>Gets or sets a value indicating whether quota rejections before any output may fail over to another account.</summary>
    public bool AllowPreOutputAccountFailover { get; init; }

    /// <summary>Gets or sets default named custom MCP servers mounted on every created session.</summary>
    public IReadOnlyList<NamedCustomMcpServer> DefaultCustomMcpServers { get; init; } = [];

    /// <summary>Gets or sets optional providers supplying per-session named custom MCP servers at session creation.</summary>
    public IReadOnlyList<ISessionMcpServerProvider> CustomMcpServerProviders { get; init; } = [];

    /// <summary>Gets or sets an optional callback invoked for each volatile live-only event emitted by any managed session.</summary>
    public Action<SessionId, AgentEvent>? OnVolatileEvent { get; init; }
}
