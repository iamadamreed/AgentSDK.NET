using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Testing;

/// <summary>
/// Reusable in-memory <see cref="IHarnessDriver"/> producing configurable <see cref="InMemoryHarnessConnection"/> instances.
/// </summary>
/// <remarks>
/// <para>
/// Register this driver in place of a real CLI harness to test session orchestration, capability
/// gating, launch planning, and permission callbacks in-memory. When <c>capabilities</c> is
/// omitted, <see cref="StaticCapabilities"/> enables all nine capability flags; pass a custom
/// <see cref="AgentCapabilities"/> instance to verify fallback behavior for constrained providers.
/// </para>
/// <para>
/// Assign <see cref="ConnectionOpened"/> to wire handlers onto each newly created
/// <see cref="InMemoryHarnessConnection"/> before the runtime starts reading or sending prompts.
/// Assign <see cref="LaunchPlanFactory"/> to customize generated <see cref="AgentLaunchPlan"/>
/// values beyond the default plan using <see cref="ExecutablePath"/>.
/// <see cref="PlannedSpecs"/> and <see cref="Connections"/> return thread-safe defensive snapshot
/// copies for assertions.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// InMemoryHarnessDriver driver = new(AgentProviderId.Claude)
/// {
///     ConnectionOpened = (connection, _, _) =&gt;
///     {
///         connection.SendPromptHandler = (prompt, key, ct) =&gt; ValueTask.CompletedTask;
///     },
/// };
/// </code>
/// </example>
public sealed class InMemoryHarnessDriver : IHarnessDriver
{
    private readonly List<InMemoryHarnessConnection> _connections = [];
    private readonly List<HarnessStartSpec> _plannedSpecs = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryHarnessDriver"/>.
    /// </summary>
    /// <param name="providerId">The provider identifier reported by this driver.</param>
    /// <param name="capabilities">Optional static capabilities; defaults to full capabilities.</param>
    /// <param name="executablePath">Optional synthetic executable path placed into launch plans.</param>
    public InMemoryHarnessDriver(
        AgentProviderId providerId,
        AgentCapabilities? capabilities = null,
        string executablePath = "/usr/bin/env")
    {
        ProviderId = providerId;
        StaticCapabilities = capabilities ?? new AgentCapabilities(
            SupportsResume: true,
            SupportsFork: true,
            SupportsStructuredOutput: true,
            SupportsImages: true,
            SupportsAudio: true,
            SupportsReasoningEffort: true,
            SupportsHttpMcp: true,
            SupportsStdioMcp: true,
            SupportsWarmMultiTurn: true);
        ExecutablePath = executablePath;
    }

    /// <inheritdoc />
    public AgentProviderId ProviderId { get; }

    /// <inheritdoc />
    public AgentCapabilities StaticCapabilities { get; }

    /// <summary>Gets the synthetic executable path emitted in launch plans.</summary>
    public string ExecutablePath { get; }

    /// <summary>Gets or sets an optional callback invoked whenever a connection is opened.</summary>
    public Action<InMemoryHarnessConnection, ILineWriter, IRuntimePermissionCallback>? ConnectionOpened { get; set; }

    /// <summary>Gets or sets an optional custom launch plan factory.</summary>
    public Func<HarnessStartSpec, AgentLaunchPlan>? LaunchPlanFactory { get; set; }

    /// <summary>Gets a snapshot of all <see cref="HarnessStartSpec"/> objects passed to <see cref="PlanLaunch"/>.</summary>
    public IReadOnlyList<HarnessStartSpec> PlannedSpecs
    {
        get
        {
            lock (_gate)
            {
                return [.. _plannedSpecs];
            }
        }
    }

    /// <summary>Gets a snapshot of all <see cref="InMemoryHarnessConnection"/> instances opened by this driver.</summary>
    public IReadOnlyList<InMemoryHarnessConnection> Connections
    {
        get
        {
            lock (_gate)
            {
                return [.. _connections];
            }
        }
    }

    /// <inheritdoc />
    public AgentLaunchPlan PlanLaunch(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        lock (_gate)
        {
            _plannedSpecs.Add(spec);
        }

        if (LaunchPlanFactory is not null)
        {
            return LaunchPlanFactory(spec);
        }

        return new AgentLaunchPlan
        {
            ExecutablePath = ExecutablePath,
            Arguments = ["in-memory-agent", spec.SessionId.Value],
            WorkingDirectory = spec.WorkingDirectory,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal),
        };
    }

    /// <inheritdoc />
    public Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(permissionCallback);
        ct.ThrowIfCancellationRequested();

        InMemoryHarnessConnection connection = new(spec, StaticCapabilities);
        lock (_gate)
        {
            _connections.Add(connection);
        }

        ConnectionOpened?.Invoke(connection, stdin, permissionCallback);
        return Task.FromResult<IHarnessConnection>(connection);
    }
}
