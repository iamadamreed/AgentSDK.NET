using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using NATS.Client.Core;
using NATS.Client.Services;

namespace AgentSdk.Nats.Services;

/// <summary>
/// Registers a worker instance with NATS Micro (<c>NATS.Client.Services</c>) so operators and
/// control planes can discover live workers via <c>$SRV.PING</c>, <c>$SRV.INFO</c>, and <c>$SRV.STATS</c>,
/// query worker status over the hierarchical <c>agentsdk.worker</c> group, and drain endpoints gracefully.
/// </summary>
public sealed class NatsWorkerMicroService : IAsyncDisposable
{
    /// <summary>Canonical NATS Micro service name.</summary>
    public const string ServiceName = "agentsdk-worker";

    /// <summary>Hierarchical NATS Micro group name prefix for worker endpoints.</summary>
    public const string WorkerGroupName = "agentsdk.worker";

    /// <summary>Endpoint name removed during graceful drain via <see cref="INatsSvcServer.RemoveEndpointAsync"/>.</summary>
    public const string StatusEndpointName = "status";

    private readonly INatsConnection _connection;
    private readonly WorkerId _workerId;
    private readonly string _version;
    private readonly Func<WorkerMicroStats> _statsProvider;
    private readonly string? _description;
    private readonly Dictionary<string, string> _metadata;
    private readonly Func<NatsSvcMsg<byte[]>, ValueTask>? _statusHandler;
    private INatsSvcServer? _server;
    private int _started;
    private int _draining;
    private int _endpointRemoved;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="NatsWorkerMicroService"/> for <paramref name="workerId"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="workerId">Worker identifier advertised in metadata and endpoint subject.</param>
    /// <param name="version">SemVer service version string (for example <c>"1.0.0"</c>).</param>
    /// <param name="statsProvider">Callback producing live <see cref="WorkerMicroStats"/> for <c>$SRV.STATS</c>.</param>
    /// <param name="description">Optional human-readable service description.</param>
    /// <param name="metadata">Optional additional metadata pairs advertised in <c>$SRV.INFO</c>.</param>
    /// <param name="statusHandler">Optional custom handler for the <c>agentsdk.worker.&lt;workerId&gt;</c> endpoint.</param>
    public NatsWorkerMicroService(
        INatsConnection connection,
        WorkerId workerId,
        string version,
        Func<WorkerMicroStats> statsProvider,
        string? description = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        Func<NatsSvcMsg<byte[]>, ValueTask>? statusHandler = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(statsProvider);

        _connection = connection;
        _workerId = workerId;
        _version = version;
        _statsProvider = statsProvider;
        _description = description;
        _statusHandler = statusHandler;

        Dictionary<string, string> merged = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        merged["worker_id"] = workerId.Value;
        _metadata = merged;
    }

    /// <summary>Gets the worker identifier advertised by this micro service.</summary>
    public WorkerId WorkerId => _workerId;

    /// <summary>Gets the advertised SemVer service version.</summary>
    public string Version => _version;

    /// <summary>Gets the hierarchical endpoint subject (<c>agentsdk.worker.&lt;sanitizedWorkerId&gt;</c>).</summary>
    public string EndpointSubject => $"{WorkerGroupName}.{SubjectRegistry.SanitizeToken(_workerId.Value)}";

    /// <summary>Gets a value indicating whether the worker has entered draining state.</summary>
    public bool IsDraining => Volatile.Read(ref _draining) != 0;

    /// <summary>Gets a value indicating whether the NATS Micro service has started.</summary>
    public bool IsStarted => _server is not null;

    /// <summary>Gets the unique NATS Micro instance identifier once started, or <see langword="null"/>.</summary>
    public string? ServiceId => _server?.GetInfo().Id;

    /// <summary>
    /// Registers the <c>agentsdk-worker</c> service and its <c>agentsdk.worker</c> endpoint group with NATS.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("NatsWorkerMicroService has already been started.");
        }

        NatsSvcConfig config = new(ServiceName, _version)
        {
            UseQueueGroup = false,
            Description = _description ?? $"AgentSDK.NET worker ({_workerId.Value})",
            Metadata = _metadata,
            StatsHandler = _ => BuildStatsSnapshot().ToJsonObject(),
        };

        NatsSvcContext svc = new(_connection);
        INatsSvcServer server = await svc.AddServiceAsync(config, ct).ConfigureAwait(false);
        try
        {
            NatsSvcServer.Group group = await server
                .AddGroupAsync(WorkerGroupName, queueGroup: null, ct)
                .ConfigureAwait(false);

            await group
                .AddEndpointAsync(
                    HandleStatusRequestAsync,
                    name: StatusEndpointName,
                    subject: SubjectRegistry.SanitizeToken(_workerId.Value),
                    queueGroup: null,
                    metadata: _metadata,
                    serializer: NatsRawSerializer<byte[]>.Default,
                    cancellationToken: ct)
                .ConfigureAwait(false);

            _server = server;
        }
        catch
        {
            await server.StopAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Returns the live <see cref="WorkerMicroStats"/> snapshot, reflecting <see cref="IsDraining"/> immediately.
    /// </summary>
    public WorkerMicroStats GetCurrentStats() => BuildStatsSnapshot();

    /// <summary>
    /// Transitions this worker to draining state and removes the active <c>agentsdk.worker</c> endpoint
    /// via <see cref="INatsSvcServer.RemoveEndpointAsync"/>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task BeginDrainAsync(CancellationToken ct = default)
    {
        Volatile.Write(ref _draining, 1);

        INatsSvcServer? server = _server;
        if (server is null || Interlocked.Exchange(ref _endpointRemoved, 1) != 0)
        {
            return;
        }

        await server.RemoveEndpointAsync(StatusEndpointName, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the underlying NATS Micro service if running.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async ValueTask StopAsync(CancellationToken ct = default)
    {
        INatsSvcServer? server = Interlocked.Exchange(ref _server, null);
        if (server is not null)
        {
            await server.StopAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
    }

    private ValueTask HandleStatusRequestAsync(NatsSvcMsg<byte[]> msg)
    {
        if (_statusHandler is not null)
        {
            return _statusHandler(msg);
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(BuildStatsSnapshot(), NatsJsonContext.Default.WorkerMicroStats);
        return msg.ReplyAsync(payload, headers: null, replyTo: null, NatsRawSerializer<byte[]>.Default);
    }

    private WorkerMicroStats BuildStatsSnapshot()
    {
        WorkerMicroStats stats = _statsProvider();
        return IsDraining && !stats.Draining ? stats with { Draining = true } : stats;
    }
}
