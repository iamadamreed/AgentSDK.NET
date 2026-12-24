using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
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
}
