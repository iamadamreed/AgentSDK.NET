using System.Collections.Concurrent;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;

namespace AgentSdk.Worker;

/// <summary>
/// Hosted worker daemon coordinating NATS fabric provisioning, capability hot-reload, toolchain probing,
/// TTL presence heartbeats, session RPC serving, admission-gated work-queue execution, and graceful drain.
/// </summary>
public sealed partial class AgentWorkerService : IHostedService, IAsyncDisposable
{
    private readonly AgentWorkerOptions _options;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly NatsSessionRegistry _sessionRegistry;
    private readonly NatsWorkerRegistry _workerRegistry;
    private readonly NatsCapabilityRegistry _capabilityRegistry;
    private readonly NatsWorkQueue _workQueue;
    private readonly WorkerToolchainProbe? _toolchainProbe;
    private readonly IWorkItemExecutor? _workItemExecutor;
    private readonly IProcessHost? _processHost;
    private readonly ICrashLoopBreaker? _crashLoopBreaker;
    private readonly IHostAdmissionController? _admissionController;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentWorkerService>? _logger;
    private readonly List<AgentProviderId> _supportedProviders;
    private readonly ConcurrentDictionary<string, Task> _inFlightWorkTasks = new(StringComparer.Ordinal);

    private IReadOnlyList<InstalledToolchain> _installedToolchains = [];
    private WorkerCapabilityAdvertisement _currentAdvertisement;
    private ITimer? _heartbeatTimer;
    private CancellationTokenSource? _pullCts;
    private Task? _pullTask;
    private int _activeWorkItemCount;
    private int _draining;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="AgentWorkerService"/>.
    /// </summary>
    public AgentWorkerService(
        AgentWorkerOptions options,
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        NatsSessionJournal journal,
        NatsSessionRegistry sessionRegistry,
        NatsWorkerRegistry workerRegistry,
        NatsCapabilityRegistry capabilityRegistry,
        NatsArtifactStore artifactStore,
        NatsWorkQueue workQueue,
        IAgentSerializer serializer,
        IEnumerable<IHarnessDriver> drivers,
        WorkerToolchainProbe? toolchainProbe = null,
        IWorkItemExecutor? workItemExecutor = null,
        IProcessHost? processHost = null,
        WorkerMcpServer? mcpServer = null,
        ICrashLoopBreaker? crashLoopBreaker = null,
        IHostAdmissionController? admissionController = null,
        TimeProvider? timeProvider = null,
        ILogger<AgentWorkerService>? logger = null,
        IAccountCredentialStore? accountCredentialStore = null,
        IAccountPool? accountPool = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(sessionRegistry);
        ArgumentNullException.ThrowIfNull(workerRegistry);
        ArgumentNullException.ThrowIfNull(capabilityRegistry);
        ArgumentNullException.ThrowIfNull(artifactStore);
        ArgumentNullException.ThrowIfNull(workQueue);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(drivers);

        IHarnessDriver[] driverList = [.. drivers];
        _options = options;
        _provisioner = provisioner;
        _sessionRegistry = sessionRegistry;
        _workerRegistry = workerRegistry;
        _capabilityRegistry = capabilityRegistry;
        _workQueue = workQueue;
        _toolchainProbe = toolchainProbe;
        _workItemExecutor = workItemExecutor;
        _processHost = processHost;
        _crashLoopBreaker = crashLoopBreaker;
        _admissionController = admissionController;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _supportedProviders = CollectSupportedProviders(driverList);

        string cacheRoot = string.IsNullOrWhiteSpace(options.BundleCacheRootDirectory)
            ? Path.Combine(
                Path.GetTempPath(),
                "agentsdk-workers",
                SubjectRegistry.SanitizeToken(options.WorkerId.Value),
                "bundles")
            : Path.GetFullPath(options.BundleCacheRootDirectory);

        BundleCache = new OnDemandBundleArchiveCache(artifactStore, cacheRoot, capabilityRegistry);
        RpcServer = new WorkerSessionRpcServer(
            connection,
            subjects,
            journal,
            sessionRegistry,
            workerRegistry,
            capabilityRegistry,
            artifactStore,
            serializer,
            options,
            driverList,
            processHost,
            mcpServer,
            crashLoopBreaker,
            admissionController,
            _timeProvider,
            accountCredentialStore,
            accountPool);

        _currentAdvertisement = BuildAdvertisement(maxConcurrency: options.MaxConcurrency);
    }

    /// <summary>Gets the most recently constructed capability and slot advertisement for this worker.</summary>
    public WorkerCapabilityAdvertisement CurrentAdvertisement => Volatile.Read(ref _currentAdvertisement);

    /// <summary>Gets a value indicating whether the worker is currently draining.</summary>
    public bool IsDraining => Volatile.Read(ref _draining) != 0;

    /// <summary>Gets the total number of active RPC turns and leased work-queue items.</summary>
    public int ActiveSlots => RpcServer.ActiveTurnCount + Volatile.Read(ref _activeWorkItemCount);

    /// <summary>Gets the local on-demand SHA-256 verified bundle archive cache.</summary>
    public OnDemandBundleArchiveCache BundleCache { get; }

    /// <summary>Gets the Core NATS session RPC server owned by this worker.</summary>
    public WorkerSessionRpcServer RpcServer { get; }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _provisioner.ProvisionAsync(cancellationToken).ConfigureAwait(false);
        await _capabilityRegistry.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        await _capabilityRegistry.StartWatchingAsync(cancellationToken).ConfigureAwait(false);
        await ReconcileOrphanedProcessesAsync(cancellationToken).ConfigureAwait(false);

        _installedToolchains = await ProbeToolchainsSafelyAsync(cancellationToken).ConfigureAwait(false);
        await PublishHeartbeatAsync(maxConcurrency: _options.MaxConcurrency, cancellationToken).ConfigureAwait(false);

        _heartbeatTimer = _timeProvider.CreateTimer(
            static state => ((AgentWorkerService)state!).OnHeartbeatTimerTick(),
            this,
            _options.HeartbeatInterval,
            _options.HeartbeatInterval);

        if (_options.EnableSessionRpcServer)
        {
            await RpcServer.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_options.EnableWorkQueueConsumer && _workItemExecutor is not null)
        {
            await _workQueue.StartAdvisoryListenerAsync(cancellationToken).ConfigureAwait(false);
            _pullCts = new CancellationTokenSource();
            CancellationToken pullToken = _pullCts.Token;
            _pullTask = Task.Run(() => RunWorkQueueLoopAsync(pullToken), CancellationToken.None);
        }

        if (_logger is not null)
        {
            LogWorkerStarted(_logger, _options.WorkerId.Value, _options.Profile, _options.MaxConcurrency);
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _draining, 1);
        RpcServer.BeginDrain();

        await StopPullLoopAsync().ConfigureAwait(false);
        await PublishDrainingHeartbeatBestEffortAsync(cancellationToken).ConfigureAwait(false);
        await WaitForActiveSlotsToDrainAsync(cancellationToken).ConfigureAwait(false);

        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;

        await RemoveWorkerBestEffortAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _draining, 1);
        RpcServer.BeginDrain();

        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;

        await StopPullLoopAsync().ConfigureAwait(false);
        await RpcServer.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ReconcileOrphanedProcessesAsync(CancellationToken ct)
    {
        if (_processHost is not IReattachableProcessHost reattachable)
        {
            return;
        }

        IReadOnlyList<OrphanProcessInfo> orphans;
        try
        {
            orphans = await reattachable.EnumerateOrphansAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogOrphanEnumerationWarning(_logger, ex);
            }

            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (OrphanProcessInfo orphan in orphans)
        {
            ct.ThrowIfCancellationRequested();
            await ReconcileSingleOrphanAsync(reattachable, orphan, now, ct).ConfigureAwait(false);
        }
    }

    private async Task ReconcileSingleOrphanAsync(
        IReattachableProcessHost reattachable,
        OrphanProcessInfo orphan,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!orphan.IsAlive)
        {
            await ReapOrphanSafelyAsync(reattachable, orphan, "dead_process", ct).ConfigureAwait(false);
            return;
        }

        if (orphan.LeaseExpiresAtUtc <= now)
        {
            await ReapOrphanSafelyAsync(reattachable, orphan, "expired_lease", ct).ConfigureAwait(false);
            return;
        }

        SessionSnapshot? snapshot = await _sessionRegistry.GetAsync(orphan.SessionId, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.State == SessionState.Closed)
        {
            await ReapOrphanSafelyAsync(reattachable, orphan, "no_active_session", ct).ConfigureAwait(false);
            return;
        }

        if (_logger is not null)
        {
            LogLiveOrphanDiscovered(
                _logger,
                orphan.SessionId.Value,
                orphan.AgentEpoch,
                orphan.Identity.ProcessId,
                orphan.LeaseExpiresAtUtc);
        }
    }

    private async Task ReapOrphanSafelyAsync(
        IReattachableProcessHost reattachable,
        OrphanProcessInfo orphan,
        string reason,
        CancellationToken ct)
    {
        try
        {
            bool reaped = await reattachable
                .ReapOrphanAsync(orphan.SessionId, orphan.AgentEpoch, ct)
                .ConfigureAwait(false);
            if (_logger is not null)
            {
                LogOrphanReaped(_logger, orphan.SessionId.Value, orphan.AgentEpoch, reason, reaped);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogOrphanReapWarning(_logger, orphan.SessionId.Value, orphan.AgentEpoch, ex);
            }
        }
    }

    private async Task<IReadOnlyList<InstalledToolchain>> ProbeToolchainsSafelyAsync(CancellationToken ct)
    {
        if (_toolchainProbe is null || _options.ToolchainsToProbe.Count == 0)
        {
            return [];
        }

        try
        {
            return await _toolchainProbe.ProbeAsync(_options.ToolchainsToProbe, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogToolchainProbeWarning(_logger, ex);
            }

            return [];
        }
    }

    private async Task RunWorkQueueLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !IsDraining)
        {
            try
            {
                if (!await CanPollWorkQueueAsync(ct).ConfigureAwait(false))
                {
                    await Task.Delay(_options.PollInterval, _timeProvider, ct).ConfigureAwait(false);
                    continue;
                }

                WorkerCapabilityAdvertisement adv = BuildAdvertisement(maxConcurrency: _options.MaxConcurrency);
                Volatile.Write(ref _currentAdvertisement, adv);

                WorkLease? lease = await _workQueue.TryDequeueAsync(adv, ct).ConfigureAwait(false);
                if (lease is null)
                {
                    await Task.Delay(_options.PollInterval, _timeProvider, ct).ConfigureAwait(false);
                    continue;
                }

                DispatchWorkLease(lease);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_logger is not null)
                {
                    LogWorkQueuePollError(_logger, ex);
                }

                await DelayIgnoringCancellationAsync(_options.PollInterval, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> CanPollWorkQueueAsync(CancellationToken ct)
    {
        if (ActiveSlots >= _options.MaxConcurrency)
        {
            return false;
        }

        if (AreAllSupportedProvidersCircuitOpen())
        {
            return false;
        }

        if (_admissionController is not null)
        {
            string probeDir = string.IsNullOrWhiteSpace(_options.WorkingDirectoryRoot)
                ? Environment.CurrentDirectory
                : _options.WorkingDirectoryRoot;
            AdmissionDecision decision = await _admissionController
                .TryAdmitProcessAsync(probeDir, tempDirectory: null, ct)
                .ConfigureAwait(false);
            if (!decision.Admitted)
            {
                return false;
            }

            _admissionController.ReleaseProcessSlot();
        }

        return true;
    }

    private bool AreAllSupportedProvidersCircuitOpen()
    {
        if (_crashLoopBreaker is null || _supportedProviders.Count == 0)
        {
            return false;
        }

        foreach (AgentProviderId provider in _supportedProviders)
        {
            if (_crashLoopBreaker.GetState(string.Concat("provider:", provider.Value)) != CircuitState.Open)
            {
                return false;
            }
        }

        return true;
    }

    private void DispatchWorkLease(WorkLease lease)
    {
        Interlocked.Increment(ref _activeWorkItemCount);
        Task workTask = Task.Run(() => ExecuteWorkLeaseAsync(lease), CancellationToken.None);
        _inFlightWorkTasks[lease.LeaseId] = workTask;
    }

    private async Task ExecuteWorkLeaseAsync(WorkLease lease)
    {
        try
        {
            WorkResult result = await _workItemExecutor!.ExecuteAsync(lease, CancellationToken.None)
                .ConfigureAwait(false);
            await _workQueue.AckAsync(lease.LeaseId, result, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogWorkExecutionError(_logger, lease.Item.Id, ex);
            }

            try
            {
                await _workQueue.NackAsync(lease.LeaseId, ex.Message, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception nackEx)
            {
                if (_logger is not null)
                {
                    LogWorkNackError(_logger, lease.Item.Id, nackEx);
                }
            }
        }
        finally
        {
            _inFlightWorkTasks.TryRemove(lease.LeaseId, out _);
            Interlocked.Decrement(ref _activeWorkItemCount);
        }
    }

    private void OnHeartbeatTimerTick()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        int maxConcurrency = IsDraining ? 0 : _options.MaxConcurrency;
        _ = Task.Run(() => PublishHeartbeatBestEffortAsync(maxConcurrency), CancellationToken.None);
    }

    private async Task PublishHeartbeatBestEffortAsync(int maxConcurrency)
    {
        try
        {
            await PublishHeartbeatAsync(maxConcurrency, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogHeartbeatError(_logger, ex);
            }
        }
    }

    private async Task PublishDrainingHeartbeatBestEffortAsync(CancellationToken ct)
    {
        try
        {
            await PublishHeartbeatAsync(maxConcurrency: 0, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogHeartbeatError(_logger, ex);
            }
        }
    }

    private async Task PublishHeartbeatAsync(int maxConcurrency, CancellationToken ct)
    {
        WorkerCapabilityAdvertisement advertisement = BuildAdvertisement(maxConcurrency);
        Volatile.Write(ref _currentAdvertisement, advertisement);
        await _workerRegistry
            .UpsertHeartbeatAsync(advertisement, _options.Os, _options.Profile, ct)
            .ConfigureAwait(false);
    }

    private WorkerCapabilityAdvertisement BuildAdvertisement(int maxConcurrency) => new()
    {
        WorkerId = _options.WorkerId,
        SupportedProviders = _supportedProviders,
        PlacementTags = _options.PlacementTags,
        InstalledToolchains = _installedToolchains,
        HostCapabilities = _options.HostCapabilities,
        MaxConcurrency = maxConcurrency,
        ActiveSlots = ActiveSlots,
        HeartbeatExpiresAtUtc = _timeProvider.GetUtcNow() + _options.HeartbeatTtl,
    };

    private async Task WaitForActiveSlotsToDrainAsync(CancellationToken ct)
    {
        DateTimeOffset deadline = _timeProvider.GetUtcNow() + _options.DrainTimeout;
        TimeSpan poll = TimeSpan.FromMilliseconds(25);

        while (ActiveSlots > 0 && _timeProvider.GetUtcNow() < deadline && !ct.IsCancellationRequested)
        {
            await DelayIgnoringCancellationAsync(poll, ct).ConfigureAwait(false);
        }
    }

    private async Task StopPullLoopAsync()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _pullCts, null);
        Task? pullTask = Interlocked.Exchange(ref _pullTask, null);

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (pullTask is not null)
        {
            try
            {
#pragma warning disable VSTHRD003 // Awaiting our own background pull loop during shutdown.
                await pullTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }

        cts?.Dispose();
    }

    private async Task RemoveWorkerBestEffortAsync(CancellationToken ct)
    {
        try
        {
            await _workerRegistry.RemoveWorkerAsync(_options.WorkerId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogWorkerRemoveWarning(_logger, ex);
            }
        }
    }

    private async Task DelayIgnoringCancellationAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during shutdown or retry backoff.
        }
    }

    private static List<AgentProviderId> CollectSupportedProviders(IHarnessDriver[] drivers)
    {
        HashSet<AgentProviderId> unique = [];
        foreach (IHarnessDriver driver in drivers)
        {
            unique.Add(driver.ProviderId);
        }

        List<AgentProviderId> sorted = [.. unique];
        sorted.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        return sorted;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent worker '{WorkerId}' started (profile={Profile}, maxConcurrency={MaxConcurrency}).")]
    private static partial void LogWorkerStarted(ILogger logger, string workerId, string profile, int maxConcurrency);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Toolchain probing failed; continuing with empty toolchain list.")]
    private static partial void LogToolchainProbeWarning(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Work-queue poll iteration failed.")]
    private static partial void LogWorkQueuePollError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Execution failed for work item '{WorkItemId}'.")]
    private static partial void LogWorkExecutionError(ILogger logger, string workItemId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to NACK work item '{WorkItemId}'.")]
    private static partial void LogWorkNackError(ILogger logger, string workItemId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to publish worker heartbeat.")]
    private static partial void LogHeartbeatError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to remove worker entry from registry during shutdown.")]
    private static partial void LogWorkerRemoveWarning(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to enumerate orphaned holder processes during worker startup.")]
    private static partial void LogOrphanEnumerationWarning(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Discovered live orphan process for active session '{SessionId}' epoch {AgentEpoch} (pid={ProcessId}, leaseExpires={LeaseExpiresAtUtc}); keeping alive for reattachment.")]
    private static partial void LogLiveOrphanDiscovered(ILogger logger, string sessionId, ulong agentEpoch, long processId, DateTimeOffset leaseExpiresAtUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reaped orphan process for session '{SessionId}' epoch {AgentEpoch} (reason={Reason}, terminated={Reaped}).")]
    private static partial void LogOrphanReaped(ILogger logger, string sessionId, ulong agentEpoch, string reason, bool reaped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to reap orphan process for session '{SessionId}' epoch {AgentEpoch}.")]
    private static partial void LogOrphanReapWarning(ILogger logger, string sessionId, ulong agentEpoch, Exception exception);
}
