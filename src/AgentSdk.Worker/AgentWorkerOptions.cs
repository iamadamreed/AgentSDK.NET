using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;

namespace AgentSdk.Worker;

/// <summary>
/// Configuration options controlling an <see cref="AgentWorkerService"/> host node.
/// </summary>
public sealed class AgentWorkerOptions
{
    /// <summary>Gets or sets the unique worker identifier advertised in the cluster registry.</summary>
    public WorkerId WorkerId { get; set; } = new("worker-1");

    /// <summary>Gets or sets the logical environment profile token (for example <c>"default"</c> or <c>"prod"</c>).</summary>
    public string Profile { get; set; } = "default";

    /// <summary>Gets or sets the normalized operating system token advertised by this worker.</summary>
    public string Os { get; set; } = OperatingSystem.IsMacOS()
        ? "macos"
        : OperatingSystem.IsWindows()
            ? "windows"
            : "linux";

    /// <summary>Gets or sets placement tags used for pool and capability routing.</summary>
    public IReadOnlyList<string> PlacementTags { get; set; } = [];

    /// <summary>Gets or sets host-specific capability flags exposed by this worker (for example <c>bw-daemon-socket</c>).</summary>
    public IReadOnlyList<string> HostCapabilities { get; set; } = [];

    /// <summary>Gets or sets CLI toolchains probed during worker startup.</summary>
    public IReadOnlyList<string> ToolchainsToProbe { get; set; } = ["dotnet", "git", "gh", "bw", "claude", "grok", "agy"];

    /// <summary>Gets or sets the maximum number of concurrently executing turns and work-queue items.</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>Gets or sets the interval between worker heartbeat updates in <c>&lt;P&gt;_WORKERS</c>.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the time-to-live duration advertised on each worker heartbeat record.</summary>
    public TimeSpan HeartbeatTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the delay between work-queue pull attempts when idle or throttled.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets or sets the maximum time to wait for active turns and leases to finish during graceful drain.</summary>
    public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets an optional root directory for caching extracted on-demand bundle archives.</summary>
    public string? BundleCacheRootDirectory { get; set; }

    /// <summary>Gets or sets an optional root directory for session working directories and worker state.</summary>
    public string? WorkingDirectoryRoot { get; set; }

    private bool? _requireOutOfProcessHolder;

    /// <summary>Gets or sets a value indicating whether DI wraps process execution with durable holder supervision.</summary>
    public bool EnableHolderSupervision { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether supervised processes must execute inside an out-of-process holder daemon.
    /// Defaults to <see cref="EnableHolderSupervision"/> when not explicitly assigned.
    /// </summary>
    public bool RequireOutOfProcessHolder
    {
        get => _requireOutOfProcessHolder ?? EnableHolderSupervision;
        set => _requireOutOfProcessHolder = value;
    }

    /// <summary>
    /// Gets or sets an optional path to the out-of-process holder executable.
    /// When omitted and <see cref="RequireOutOfProcessHolder"/> is <see langword="true"/>, defaults to <see cref="Environment.ProcessPath"/>.
    /// </summary>
    public string? HolderExecutablePath { get; set; }

    /// <summary>Gets or sets an optional OS-level sandbox policy applied to launched agent processes.</summary>
    public SandboxPolicy? SandboxPolicy { get; set; }

    /// <summary>Gets or sets the default idle duration before sleeping warm CLI processes (0 MB RAM).</summary>
    public TimeSpan? DefaultIdleSleepTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets a value indicating whether the Core NATS session RPC server is started with the worker.</summary>
    public bool EnableSessionRpcServer { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the JetStream work-queue pull consumer loop is started when an executor is registered.</summary>
    public bool EnableWorkQueueConsumer { get; set; } = true;

    /// <summary>Gets or sets default named custom MCP servers mounted on every created session.</summary>
    public IReadOnlyList<NamedCustomMcpServer> DefaultCustomMcpServers { get; set; } = [];

    /// <summary>Gets or sets optional providers supplying per-session named custom MCP servers at session creation.</summary>
    public IReadOnlyList<ISessionMcpServerProvider> CustomMcpServerProviders { get; set; } = [];
}
