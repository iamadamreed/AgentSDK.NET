using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Mcp;
using AgentSdk.Session.Collaboration;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;

namespace AgentSdk.Session;

/// <summary>
/// Local zero-NATS implementation of <see cref="IAgentClient"/> orchestrating
/// <see cref="SessionRuntime"/> actors, capability bundle materialization, permissions,
/// and embedded <see cref="WorkerMcpServer"/> yield-and-hibernate bindings.
/// </summary>
public sealed class DirectAgentClient : IAgentClient
{
    private static readonly ToolCapability[] AllToolCapabilities =
    [
        ToolCapability.FileRead,
        ToolCapability.FileSearch,
        ToolCapability.FileWrite,
        ToolCapability.ShellExec,
        ToolCapability.WebFetch,
        ToolCapability.WebSearch,
        ToolCapability.McpAccess,
        ToolCapability.ToolDiscovery,
        ToolCapability.Subagent,
    ];

    private static readonly ToolCapability[] BuiltInCapabilities =
    [
        ToolCapability.FileRead,
        ToolCapability.FileSearch,
        ToolCapability.FileWrite,
        ToolCapability.ShellExec,
        ToolCapability.WebFetch,
        ToolCapability.WebSearch,
    ];

    private readonly ICapabilityRegistry _capabilityRegistry;
    private readonly IBundleMaterializer _bundleMaterializer;
    private readonly WorkerMcpServer? _mcpServer;
    private readonly IProcessHost _processHost;
    private readonly Dictionary<AgentProviderId, IHarnessDriver> _drivers;
    private readonly ISessionJournal _journal;
    private readonly ISessionRegistry _registry;
    private readonly IArtifactStore _artifactStore;
    private readonly IToolPolicyCompiler _toolPolicyCompiler;
    private readonly TimeProvider _timeProvider;
    private readonly string _sessionStateRoot;
    private readonly string _defaultWorkingDirectory;
    private readonly TimeSpan? _defaultIdleSleepTimeout;
    private readonly ICrashLoopBreaker? _crashLoopBreaker;
    private readonly IHostAdmissionController? _admissionController;
    private readonly IAccountCredentialStore? _accountCredentialStore;
    private readonly IOAuthRefreshCoordinator? _oauthRefreshCoordinator;
    private readonly IAccountPool? _accountPool;
    private readonly IReadOnlyList<NamedCustomMcpServer> _defaultCustomMcpServers;
    private readonly IReadOnlyList<ISessionMcpServerProvider> _customMcpServerProviders;
    private readonly bool _allowAccountSwitchOnResume;
    private readonly bool _allowPreOutputAccountFailover;
    private readonly ConcurrentDictionary<string, SessionRuntime> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentSessionOptions> _sessionOptionsById = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _mcpTokensBySession = new(StringComparer.Ordinal);
    private readonly InMemoryCollaborationBusHandler _collaborationHandler;
    private readonly InMemorySubagentBusHandler _subagentHandler;
    private readonly DirectYieldHandler _yieldHandler;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="DirectAgentClient"/>.
    /// </summary>
    /// <param name="options">The client wiring options.</param>
    public DirectAgentClient(DirectAgentClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _capabilityRegistry = options.CapabilityRegistry ?? new InMemoryCapabilityRegistry();
        _toolPolicyCompiler = options.ToolPolicyCompiler ?? new ToolPolicyCompiler();
        _bundleMaterializer = options.BundleMaterializer ?? new BundleMaterializer(_toolPolicyCompiler);
        _mcpServer = options.McpServer;
        _processHost = options.ProcessHost ?? new LocalProcessHost(_timeProvider);
        _artifactStore = options.ArtifactStore ?? new InMemoryArtifactStore(_timeProvider);
        _sessionStateRoot = string.IsNullOrWhiteSpace(options.SessionStateRootDirectory)
            ? Path.Combine(Path.GetTempPath(), "agentsdk-sessions")
            : Path.GetFullPath(options.SessionStateRootDirectory);
        _defaultWorkingDirectory = !string.IsNullOrWhiteSpace(options.DefaultWorkingDirectory)
            ? Path.GetFullPath(options.DefaultWorkingDirectory)
            : Environment.CurrentDirectory;
        _defaultIdleSleepTimeout = options.DefaultIdleSleepTimeout;
        _crashLoopBreaker = options.CrashLoopBreaker;
        _admissionController = options.AdmissionController;
        _accountCredentialStore = options.AccountCredentialStore;
        _oauthRefreshCoordinator = options.OAuthRefreshCoordinator
            ?? (options.AccountCredentialStore is { } credentialStore
                ? new SingleFlightOAuthRefreshCoordinator(credentialStore)
                : null);
        _accountPool = options.AccountPool;
        _defaultCustomMcpServers = options.DefaultCustomMcpServers;
        _customMcpServerProviders = options.CustomMcpServerProviders;
        _allowAccountSwitchOnResume = options.AllowAccountSwitchOnResume;
        _allowPreOutputAccountFailover = options.AllowPreOutputAccountFailover;

        if (options.Journal is null && options.Registry is null)
        {
            InMemorySessionStore sharedStore = new();
            _journal = sharedStore;
            _registry = sharedStore;
        }
        else
        {
            InMemorySessionStore? fallback = options.Journal is null || options.Registry is null
                ? new InMemorySessionStore()
                : null;
            _journal = options.Journal ?? fallback!;
            _registry = options.Registry ?? fallback!;
        }

        _drivers = new Dictionary<AgentProviderId, IHarnessDriver>();
        foreach (IHarnessDriver driver in options.Drivers)
        {
            _drivers[driver.ProviderId] = driver;
        }

        _collaborationHandler = new InMemoryCollaborationBusHandler(_timeProvider);
        _yieldHandler = new DirectYieldHandler(this);
        _subagentHandler = new InMemorySubagentBusHandler(
            spawnDelegate: _yieldHandler.CreateChildSessionAsync,
            forkDelegate: _yieldHandler.ForkChildSessionAsync,
            awaitDelegate: _yieldHandler.RegisterSubagentWaitAsync,
            timeProvider: _timeProvider);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> CreateSessionAsync(
        AgentSessionOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        AgentPackage package = ResolveAgentPackage(options);
        AgentProviderId provider = SelectProvider(options, package);

        if (!_drivers.TryGetValue(provider, out IHarnessDriver? driver))
        {
            throw new InvalidOperationException($"No harness driver registered for provider '{provider}'.");
        }

        SessionId sessionId = options.SessionId ?? new SessionId(string.Concat("sess-", Guid.NewGuid().ToString("N")));
        (string configDir, string tempDir) = CreateSessionDirectories(sessionId);
        List<NamedCustomMcpServer> mergedCustomServers = await ResolveCustomMcpServersAsync(sessionId, options, ct)
            .ConfigureAwait(false);
        (SessionMcpBinding? mcpBinding, List<McpServerConfig> mcpConfigs, Dictionary<string, Uri> gatewayEndpoints) =
            await BindMcpServerAsync(sessionId, options.RunId, package, mergedCustomServers, ct).ConfigureAwait(false);

        List<string> additionalMcpNames = BuildAdditionalMcpServerNames(mcpBinding, mergedCustomServers);
        ToolPolicySpec effectivePolicy = ResolveEffectiveToolPolicy(package, options.DisableBuiltInTools);
        AgentPackage effectivePackage = options.DisableBuiltInTools
            ? package with { Tools = effectivePolicy }
            : package;

        BundleMaterializationResult materialized = await MaterializeBundleAsync(
            provider, effectivePackage, configDir, gatewayEndpoints, additionalMcpNames, ct).ConfigureAwait(false);
        mcpConfigs.AddRange(materialized.McpServers);
        if (mcpBinding is not null)
        {
            _mcpTokensBySession[sessionId.Value] = mcpBinding.Token;
        }

        SessionSnapshot initialSnapshot = BuildInitialSnapshot(sessionId, provider, options);
        await _registry.SaveAsync(initialSnapshot, ct).ConfigureAwait(false);

        return StartRuntime(
            initialSnapshot,
            driver,
            effectivePolicy,
            package,
            Path.GetFullPath(options.WorkingDirectory),
            configDir,
            tempDir,
            options.SystemPromptOverride ?? package.SystemPrompt,
            ResolveModel(options, package, provider),
            options.EffortOverride ?? package.Model.Effort,
            options,
            materialized,
            mcpConfigs);
    }

    private (string ConfigDir, string TempDir) CreateSessionDirectories(SessionId sessionId)
    {
        string sessionRoot = Path.Combine(_sessionStateRoot, sessionId.Value);
        string configDir = Path.Combine(sessionRoot, "config");
        string tempDir = Path.Combine(sessionRoot, "tmp");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(tempDir);
        return (configDir, tempDir);
    }

    private static string? ResolveModel(AgentSessionOptions options, AgentPackage package, AgentProviderId provider) =>
        options.ModelOverride
        ?? (package.Model.ProviderModelOverrides is not null
            && package.Model.ProviderModelOverrides.TryGetValue(provider, out string? mappedModel)
                ? mappedModel
                : null);

    private SessionSnapshot BuildInitialSnapshot(
        SessionId sessionId,
        AgentProviderId provider,
        AgentSessionOptions options) => new()
        {
            SessionId = sessionId,
            Provider = provider,
            RunId = options.RunId,
            AgentSlug = options.Agent,
            AccountId = options.AccountId,
            State = SessionState.AsleepIdle,
            ParentSessionId = options.ParentSessionId,
            Depth = options.Depth,
            UpdatedAtUtc = _timeProvider.GetUtcNow(),
        };

    private SessionRuntime StartRuntime(
        SessionSnapshot initialSnapshot,
        IHarnessDriver driver,
        ToolPolicySpec effectivePolicy,
        AgentPackage package,
        string workingDir,
        string configDir,
        string tempDir,
        string systemPrompt,
        string? model,
        ReasoningEffort? effort,
        AgentSessionOptions options,
        BundleMaterializationResult materialized,
        List<McpServerConfig> mcpConfigs)
    {
        CompiledToolPermissionPolicy permissionPolicy = new(
            effectivePolicy,
            workingDir,
            _toolPolicyCompiler,
            initialSnapshot.Provider);

        SessionRuntime runtime = new(new SessionRuntimeOptions
        {
            InitialSnapshot = initialSnapshot,
            Driver = driver,
            ProcessHost = _processHost,
            Journal = _journal,
            Registry = _registry,
            PermissionPolicy = permissionPolicy,
            WorkingDirectory = workingDir,
            ConfigDirectory = configDir,
            TempDirectory = tempDir,
            SystemPromptSnapshot = systemPrompt,
            InitialStartMode = StartMode.New,
            Model = model,
            Effort = effort,
            AccountId = options.AccountId,
            AccountCredentialStore = _accountCredentialStore,
            OAuthRefreshCoordinator = _oauthRefreshCoordinator,
            AccountPool = _accountPool,
            AllowAccountSwitchOnResume = options.AllowAccountSwitchOnResume || _allowAccountSwitchOnResume,
            AllowPreOutputAccountFailover = options.AllowPreOutputAccountFailover || _allowPreOutputAccountFailover,
            Bundle = materialized.Bundle,
            DisableBackgroundTasks = options.DisableBackgroundTasks,
            AllowedTools = materialized.ToolPolicy.AllowedTools,
            DisallowedTools = materialized.ToolPolicy.DisallowedTools,
            AllowedBuiltInTools = materialized.ToolPolicy.AllowedBuiltInTools,
            McpServers = mcpConfigs,
            OutputJsonSchema = options.OutputJsonSchema ?? package.OutputJsonSchema,
            IdleSleepTimeout = options.IdleSleepTimeout ?? _defaultIdleSleepTimeout,
            MaxTurns = options.MaxTurns ?? package.Budgets.MaxTurns,
            MaxCostUsd = options.MaxCostUsd ?? package.Budgets.MaxCostUsd,
            MaxCostPerTurnUsd = options.MaxCostPerTurnUsd,
            FallbackModel = options.FallbackModel,
            MaxStepsPerTurn = options.MaxStepsPerTurn,
            DisableBuiltInTools = options.DisableBuiltInTools || materialized.ToolPolicy.DisableBuiltInTools,
            AdditionalPathDirectories = options.AdditionalPathDirectories,
            ExtraEnvironment = options.ExtraEnvironment,
            ProviderOptionsJson = ResolveProviderOptionsJson(options, initialSnapshot.Provider),
            TimeProvider = _timeProvider,
            CrashLoopBreaker = _crashLoopBreaker,
            AdmissionController = _admissionController,
            SessionStateRootDirectory = _sessionStateRoot,
            OnForked = RegisterForkedRuntimeAsync,
            OnClosed = CleanupSessionBindingsAsync,
        });

        _sessions[initialSnapshot.SessionId.Value] = runtime;
        _sessionOptionsById[initialSnapshot.SessionId.Value] = options;
        return runtime;
    }

    /// <inheritdoc />
    public async Task<IAgentSession> AttachSessionAsync(
        SessionId sessionId,
        SessionAttachOptions? options = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (_sessions.TryGetValue(sessionId.Value, out SessionRuntime? existing))
        {
            if (existing.CurrentSnapshot.State != SessionState.Closed)
            {
                return existing;
            }

            _sessions.TryRemove(sessionId.Value, out _);
        }

        SessionSnapshot? snapshot = await _registry.GetAsync(sessionId, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            throw new SessionNotFoundException(sessionId);
        }

        if (!_drivers.TryGetValue(snapshot.Provider, out IHarnessDriver? driver))
        {
            throw new InvalidOperationException($"No harness driver registered for provider '{snapshot.Provider}'.");
        }

        IReadOnlyList<AgentEvent> history = await _journal.ReadRangeAsync(sessionId, afterSequence: 0, maxCount: int.MaxValue, ct)
            .ConfigureAwait(false);
        SessionSnapshot replayed = history.Count > 0 ? SessionFold.Replay(snapshot, history) : snapshot;
        AgentSessionOptions effectiveOptions = ResolveAttachOptions(sessionId, replayed, options);
        SessionRuntime runtime = await PrepareAttachedRuntimeAsync(sessionId, replayed, driver, effectiveOptions, ct)
            .ConfigureAwait(false);

        if (replayed.ActiveProcess is not null && replayed.AgentEpoch > 0)
        {
            _ = await runtime.TryReattachActiveProcessAsync(ct).ConfigureAwait(false);
        }

        return runtime;
    }

    private AgentSessionOptions ResolveAttachOptions(
        SessionId sessionId,
        SessionSnapshot replayed,
        SessionAttachOptions? attachOptions)
    {
        if (attachOptions?.SessionOptions is { } supplied)
        {
            _sessionOptionsById[sessionId.Value] = supplied;
            return supplied;
        }

        return _sessionOptionsById.GetValueOrDefault(sessionId.Value) ?? BuildFallbackAttachOptions(replayed);
    }

    private AgentSessionOptions BuildFallbackAttachOptions(SessionSnapshot replayed) => new()
    {
        SessionId = replayed.SessionId,
        RunId = replayed.RunId,
        Agent = replayed.AgentSlug,
        ProviderOverride = replayed.Provider,
        AccountId = replayed.AccountId,
        WorkingDirectory = _defaultWorkingDirectory,
    };

    private async Task<SessionRuntime> PrepareAttachedRuntimeAsync(
        SessionId sessionId,
        SessionSnapshot replayed,
        IHarnessDriver driver,
        AgentSessionOptions effectiveOptions,
        CancellationToken ct)
    {
        AgentPackage effectivePackage = replayed.AgentSlug is not null
            ? _capabilityRegistry.GetAgent(replayed.AgentSlug) ?? CreateAdHocPackage()
            : CreateAdHocPackage();
        (string configDir, string tempDir) = CreateSessionDirectories(sessionId);

        List<NamedCustomMcpServer> mergedCustomServers = await ResolveCustomMcpServersAsync(sessionId, effectiveOptions, ct)
            .ConfigureAwait(false);
        (SessionMcpBinding? mcpBinding, List<McpServerConfig> mcpConfigs, Dictionary<string, Uri> gatewayEndpoints) =
            await BindMcpServerAsync(sessionId, replayed.RunId ?? effectiveOptions.RunId, effectivePackage, mergedCustomServers, ct)
                .ConfigureAwait(false);
        if (mcpBinding is not null)
        {
            _mcpTokensBySession[sessionId.Value] = mcpBinding.Token;
        }

        List<string> additionalMcpNames = BuildAdditionalMcpServerNames(mcpBinding, mergedCustomServers);
        ToolPolicySpec effectivePolicy = ResolveEffectiveToolPolicy(effectivePackage, effectiveOptions.DisableBuiltInTools);
        AgentPackage policyPackage = effectiveOptions.DisableBuiltInTools
            ? effectivePackage with { Tools = effectivePolicy }
            : effectivePackage;

        BundleMaterializationResult materialized = await MaterializeBundleAsync(
            replayed.Provider, policyPackage, configDir, gatewayEndpoints, additionalMcpNames, ct).ConfigureAwait(false);
        mcpConfigs.AddRange(materialized.McpServers);

        SessionRuntime runtime = CreateAttachedRuntime(
            replayed, driver, effectivePackage, effectivePolicy, effectiveOptions, configDir, tempDir, materialized, mcpConfigs);
        _sessions[sessionId.Value] = runtime;
        return runtime;
    }

    private SessionRuntime CreateAttachedRuntime(
        SessionSnapshot replayed,
        IHarnessDriver driver,
        AgentPackage effectivePackage,
        ToolPolicySpec effectivePolicy,
        AgentSessionOptions effectiveOptions,
        string configDir,
        string tempDir,
        BundleMaterializationResult materialized,
        List<McpServerConfig> mcpConfigs)
    {
        string workingDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(effectiveOptions.WorkingDirectory)
                ? _defaultWorkingDirectory
                : effectiveOptions.WorkingDirectory);

        return new SessionRuntime(new SessionRuntimeOptions
        {
            InitialSnapshot = replayed,
            Driver = driver,
            ProcessHost = _processHost,
            Journal = _journal,
            Registry = _registry,
            PermissionPolicy = new CompiledToolPermissionPolicy(
                effectivePolicy,
                workingDir,
                _toolPolicyCompiler,
                replayed.Provider),
            WorkingDirectory = workingDir,
            ConfigDirectory = configDir,
            TempDirectory = tempDir,
            SystemPromptSnapshot = effectiveOptions.SystemPromptOverride ?? effectivePackage.SystemPrompt,
            InitialStartMode = string.IsNullOrEmpty(replayed.VendorSessionId) ? StartMode.New : StartMode.Resume,
            Model = ResolveModel(effectiveOptions, effectivePackage, replayed.Provider),
            Effort = effectiveOptions.EffortOverride ?? effectivePackage.Model.Effort,
            AccountId = effectiveOptions.AccountId ?? replayed.AccountId,
            AccountCredentialStore = _accountCredentialStore,
            OAuthRefreshCoordinator = _oauthRefreshCoordinator,
            AccountPool = _accountPool,
            AllowAccountSwitchOnResume = effectiveOptions.AllowAccountSwitchOnResume || _allowAccountSwitchOnResume,
            AllowPreOutputAccountFailover = effectiveOptions.AllowPreOutputAccountFailover || _allowPreOutputAccountFailover,
            Bundle = materialized.Bundle,
            DisableBackgroundTasks = effectiveOptions.DisableBackgroundTasks,
            AllowedTools = materialized.ToolPolicy.AllowedTools,
            DisallowedTools = materialized.ToolPolicy.DisallowedTools,
            AllowedBuiltInTools = materialized.ToolPolicy.AllowedBuiltInTools,
            DisableBuiltInTools = effectiveOptions.DisableBuiltInTools || materialized.ToolPolicy.DisableBuiltInTools,
            McpServers = mcpConfigs,
            OutputJsonSchema = effectiveOptions.OutputJsonSchema ?? effectivePackage.OutputJsonSchema,
            IdleSleepTimeout = effectiveOptions.IdleSleepTimeout ?? _defaultIdleSleepTimeout,
            MaxTurns = effectiveOptions.MaxTurns ?? effectivePackage.Budgets.MaxTurns,
            MaxCostUsd = effectiveOptions.MaxCostUsd ?? effectivePackage.Budgets.MaxCostUsd,
            MaxCostPerTurnUsd = effectiveOptions.MaxCostPerTurnUsd,
            FallbackModel = effectiveOptions.FallbackModel,
            MaxStepsPerTurn = effectiveOptions.MaxStepsPerTurn,
            AdditionalPathDirectories = effectiveOptions.AdditionalPathDirectories,
            ExtraEnvironment = effectiveOptions.ExtraEnvironment,
            ProviderOptionsJson = ResolveProviderOptionsJson(effectiveOptions, replayed.Provider),
            TimeProvider = _timeProvider,
            CrashLoopBreaker = _crashLoopBreaker,
            AdmissionController = _admissionController,
            SessionStateRootDirectory = _sessionStateRoot,
            OnForked = RegisterForkedRuntimeAsync,
            OnClosed = CleanupSessionBindingsAsync,
        });
    }

    /// <inheritdoc />
    public async Task<IAgentSession> ForkSessionAsync(
        SessionId sourceSessionId,
        SessionForkOptions? options = null,
        CancellationToken ct = default)
    {
        IAgentSession parent = await AttachSessionAsync(sourceSessionId, options: null, ct).ConfigureAwait(false);
        return await parent.ForkAsync(options, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IAgentSession session = await CreateSessionAsync(request.Session, ct).ConfigureAwait(false);
        try
        {
            TurnResult turn = await session.SendAsync(request.Prompt, request.SendOptions, ct).ConfigureAwait(false);
            SessionSnapshot snapshot = session.CurrentSnapshot;
            return new AgentRunResult(turn, snapshot);
        }
        finally
        {
            if (request.CloseAfterRun)
            {
                await session.CloseAsync(SessionCloseReason.Completed, CancellationToken.None).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> StreamRunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IAgentSession session = await CreateSessionAsync(request.Session, ct).ConfigureAwait(false);
        try
        {
            await foreach (AgentEvent evt in session.StreamTurnAsync(request.Prompt, request.SendOptions, ct).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
        finally
        {
            if (request.CloseAfterRun)
            {
                await session.CloseAsync(SessionCloseReason.Completed, CancellationToken.None).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default)
    {
        return _registry.ListAsync(filter, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        List<AgentProviderId> providers = [.. _drivers.Keys];
        providers.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));

        WorkerNodeInfo localNode = new()
        {
            WorkerId = new WorkerId("local"),
            SupportedProviders = providers,
            ActiveSlots = _sessions.Count,
            MaxConcurrency = Math.Max(1, Environment.ProcessorCount),
            LastHeartbeatUtc = _timeProvider.GetUtcNow(),
        };

        return Task.FromResult<IReadOnlyList<WorkerNodeInfo>>([localNode]);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<SessionRuntime> runtimes = [.. _sessions.Values];
        _sessions.Clear();
        _sessionOptionsById.Clear();

        foreach (SessionRuntime runtime in runtimes)
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
        }

        foreach (string token in _mcpTokensBySession.Values)
        {
            _mcpServer?.RevokeSession(token);
        }

        _mcpTokensBySession.Clear();
    }

    private AgentPackage ResolveAgentPackage(AgentSessionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Agent))
        {
            return CreateAdHocPackage();
        }

        AgentPackage? found = _capabilityRegistry.GetAgent(options.Agent);
        return found ?? throw new InvalidOperationException($"Agent package '{options.Agent}' was not found in the capability registry.");
    }

    private static AgentPackage CreateAdHocPackage() => new()
    {
        Slug = "ad-hoc",
        Version = "1.0.0",
        DisplayName = "Ad-Hoc Session",
        Description = "Direct ad-hoc agent session.",
        SystemPrompt = string.Empty,
        Model = new ModelIntent(ModelTier.BalancedCoding),
        Tools = new ToolPolicySpec
        {
            Allowed = AllToolCapabilities,
        },
        SdkToolPacks =
        [
            WorkerMcpServer.ArtifactsPack,
            WorkerMcpServer.HumanGatesPack,
            WorkerMcpServer.SubagentsPack,
        ],
    };

    private AgentProviderId SelectProvider(AgentSessionOptions options, AgentPackage package)
    {
        if (options.ProviderOverride.HasValue)
        {
            return options.ProviderOverride.Value;
        }

        if (package.Model.PreferredProvider.HasValue)
        {
            return package.Model.PreferredProvider.Value;
        }

        if (package.Model.FallbackOrder is { Count: > 0 })
        {
            return package.Model.FallbackOrder[0];
        }

        foreach (AgentProviderId registered in _drivers.Keys)
        {
            return registered;
        }

        throw new InvalidOperationException("No harness drivers are registered on DirectAgentClient.");
    }

    private async Task<List<NamedCustomMcpServer>> ResolveCustomMcpServersAsync(
        SessionId sessionId,
        AgentSessionOptions options,
        CancellationToken ct)
    {
        List<NamedCustomMcpServer> merged = [];
        if (_defaultCustomMcpServers.Count > 0)
        {
            merged.AddRange(_defaultCustomMcpServers);
        }

        foreach (ISessionMcpServerProvider provider in _customMcpServerProviders)
        {
            IReadOnlyList<NamedCustomMcpServer> provided = await provider
                .GetServersAsync(sessionId, options, ct)
                .ConfigureAwait(false);
            if (provided.Count > 0)
            {
                merged.AddRange(provided);
            }
        }

        return merged;
    }

    private static string? ResolveProviderOptionsJson(AgentSessionOptions options, AgentProviderId provider) =>
        options.ProviderOptionsJson is { } map
        && map.TryGetValue(provider, out string? json)
        && !string.IsNullOrWhiteSpace(json)
            ? json
            : null;

    private static ToolPolicySpec ResolveEffectiveToolPolicy(AgentPackage package, bool disableBuiltInTools = false)
    {
        ToolPolicySpec policy = package.Tools;
        if (disableBuiltInTools)
        {
            List<ToolCapability> allowed = [.. policy.Allowed.Where(static c => !IsBuiltInCapability(c))];
            List<ToolCapability> denied = [.. policy.Denied];
            foreach (ToolCapability builtIn in BuiltInCapabilities)
            {
                if (!denied.Contains(builtIn))
                {
                    denied.Add(builtIn);
                }
            }

            policy = policy with { Allowed = allowed, Denied = denied };
        }

        if (package.Skills.Count > 0
            && !policy.Denied.Contains(ToolCapability.SkillInvoke)
            && !policy.Allowed.Contains(ToolCapability.SkillInvoke))
        {
            return policy with { Allowed = [.. policy.Allowed, ToolCapability.SkillInvoke] };
        }

        return policy;
    }

    private static bool IsBuiltInCapability(ToolCapability capability) =>
        capability is ToolCapability.FileRead
            or ToolCapability.FileSearch
            or ToolCapability.FileWrite
            or ToolCapability.ShellExec
            or ToolCapability.WebFetch
            or ToolCapability.WebSearch;

    private static List<string> BuildAdditionalMcpServerNames(
        SessionMcpBinding? mcpBinding,
        List<NamedCustomMcpServer> customServers)
    {
        if (mcpBinding is null)
        {
            return [];
        }

        List<string> names = new(1 + customServers.Count) { "agentsdk-worker" };
        foreach (NamedCustomMcpServer server in customServers)
        {
            names.Add(server.Name);
        }

        return names;
    }

    private async Task<(SessionMcpBinding? Binding, List<McpServerConfig> McpConfigs, Dictionary<string, Uri> GatewayEndpoints)>
        BindMcpServerAsync(
            SessionId sessionId,
            RunId? runId,
            AgentPackage package,
            IReadOnlyList<NamedCustomMcpServer> customServers,
            CancellationToken ct)
    {
        List<McpServerConfig> mcpConfigs = [];
        Dictionary<string, Uri> gatewayEndpoints = new(StringComparer.Ordinal);

        if (_mcpServer is null)
        {
            return (null, mcpConfigs, gatewayEndpoints);
        }

        await _mcpServer.StartAsync(ct).ConfigureAwait(false);

        HashSet<string> toolPacks = ResolveToolPacks(package);
        List<McpGatewayUpstream> upstreams = BuildGatewayUpstreams(package);

        SessionMcpBinding binding = _mcpServer.RegisterSession(new SessionCapabilityRegistration
        {
            SessionId = sessionId,
            RunId = runId,
            AgentSlug = package.Slug,
            GrantedToolPacks = toolPacks,
            CustomServers = customServers,
            ArtifactStore = _artifactStore,
            CollaborationHandler = _collaborationHandler,
            HumanGateHandler = _yieldHandler,
            SubagentHandler = _yieldHandler,
            UpstreamServers = upstreams,
        });

        mcpConfigs.Add(new McpServerConfig
        {
            Name = "agentsdk-worker",
            Transport = McpTransportKind.StreamableHttp,
            Endpoint = binding.WorkerMcpUri,
        });

        foreach (NamedCustomMcpServer server in customServers)
        {
            mcpConfigs.Add(new McpServerConfig
            {
                Name = server.Name,
                Transport = McpTransportKind.StreamableHttp,
                Endpoint = binding.CustomServerUris[server.Name],
                AlwaysLoad = server.AlwaysLoad,
            });
        }

        foreach (KeyValuePair<string, Uri> kvp in binding.GatewayUris)
        {
            gatewayEndpoints[kvp.Key] = kvp.Value;
        }

        return (binding, mcpConfigs, gatewayEndpoints);
    }

    private static HashSet<string> ResolveToolPacks(AgentPackage package)
    {
        HashSet<string> toolPacks = new(StringComparer.Ordinal);
        if (package.SdkToolPacks.Count > 0)
        {
            foreach (string pack in package.SdkToolPacks)
            {
                toolPacks.Add(pack);
            }
        }
        else
        {
            toolPacks.Add(WorkerMcpServer.ArtifactsPack);
            toolPacks.Add(WorkerMcpServer.HumanGatesPack);
            toolPacks.Add(WorkerMcpServer.SubagentsPack);
        }

        return toolPacks;
    }

    private List<McpGatewayUpstream> BuildGatewayUpstreams(AgentPackage package)
    {
        List<McpGatewayUpstream> upstreams = [];
        foreach (string serverName in package.McpServers)
        {
            CanonicalMcpServer? server = _capabilityRegistry.GetMcpServer(serverName);
            if (server is null)
            {
                continue;
            }

            McpGatewayFilter? filter = null;
            if (package.McpToolFilters.TryGetValue(serverName, out McpToolFilter? toolFilter))
            {
                filter = new McpGatewayFilter
                {
                    AllowTools = toolFilter.AllowedTools is { Count: > 0 }
                        ? new HashSet<string>(toolFilter.AllowedTools, StringComparer.Ordinal)
                        : null,
                    DenyTools = toolFilter.DeniedTools is { Count: > 0 }
                        ? new HashSet<string>(toolFilter.DeniedTools, StringComparer.Ordinal)
                        : null,
                };
            }

            Dictionary<string, string> credentialHeaders = BuildCredentialHeaders(server);
            switch (server)
            {
                case StreamableHttpMcpServer http:
                    upstreams.Add(new McpGatewayUpstream
                    {
                        Name = http.Name,
                        Transport = McpTransportKind.StreamableHttp,
                        Endpoint = http.Endpoint,
                        CredentialHeaders = credentialHeaders,
                        StaticHeaders = http.StaticHeaders,
                        ToolFilter = filter,
                    });
                    break;

                case LegacySseMcpServer sse:
                    upstreams.Add(new McpGatewayUpstream
                    {
                        Name = sse.Name,
                        Transport = McpTransportKind.LegacySse,
                        Endpoint = sse.SseEndpoint,
                        CredentialHeaders = credentialHeaders,
                        StaticHeaders = sse.StaticHeaders,
                        ToolFilter = filter,
                    });
                    break;
            }
        }

        return upstreams;
    }

    private static Dictionary<string, string> BuildCredentialHeaders(CanonicalMcpServer server)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (CredentialRef credential in server.Credentials)
        {
            if (!string.IsNullOrWhiteSpace(credential.TargetHeaderOrEnv)
                && !string.IsNullOrWhiteSpace(credential.Key))
            {
                headers[credential.TargetHeaderOrEnv] = credential.Key;
            }
        }

        return headers;
    }

    private async Task<BundleMaterializationResult> MaterializeBundleAsync(
        AgentProviderId provider,
        AgentPackage package,
        string configDir,
        IReadOnlyDictionary<string, Uri> gatewayEndpoints,
        IReadOnlyList<string> additionalMcpServerNames,
        CancellationToken ct)
    {
        List<SkillPackage> skills = [];
        foreach (string skillName in package.Skills)
        {
            SkillPackage? skill = _capabilityRegistry.GetSkill(skillName);
            if (skill is not null)
            {
                skills.Add(skill);
            }
        }

        List<CanonicalMcpServer> mcpServers = [];
        foreach (string serverName in package.McpServers)
        {
            CanonicalMcpServer? server = _capabilityRegistry.GetMcpServer(serverName);
            if (server is not null)
            {
                mcpServers.Add(server);
            }
        }

        List<AgentPackage> subagents = [];
        foreach (string subSlug in package.Subagents.AllowedSubagents)
        {
            AgentPackage? sub = _capabilityRegistry.GetAgent(subSlug);
            if (sub is not null)
            {
                subagents.Add(sub);
            }
        }

        return await _bundleMaterializer.MaterializeAsync(
            new BundleMaterializationRequest
            {
                Provider = provider,
                Agent = package,
                Skills = skills,
                McpServers = mcpServers,
                Subagents = subagents,
                GatewayEndpoints = gatewayEndpoints,
                AdditionalMcpServerNames = additionalMcpServerNames,
                ConfigDirectory = configDir,
            },
            ct).ConfigureAwait(false);
    }

    private Task RegisterForkedRuntimeAsync(SessionRuntime child)
    {
        _sessions[child.Id.Value] = child;
        return Task.CompletedTask;
    }

    private Task CleanupSessionBindingsAsync(SessionId sessionId)
    {
        _sessions.TryRemove(sessionId.Value, out _);
        _sessionOptionsById.TryRemove(sessionId.Value, out _);
        if (_mcpTokensBySession.TryRemove(sessionId.Value, out string? token))
        {
            _mcpServer?.RevokeSession(token);
        }

        return Task.CompletedTask;
    }

    private bool TryGetSession(SessionId sessionId, out SessionRuntime? runtime) =>
        _sessions.TryGetValue(sessionId.Value, out runtime);

    private sealed class DirectYieldHandler(DirectAgentClient owner) : IHumanGateBusHandler, ISubagentBusHandler
    {
        public async Task<HumanGateYieldResult> AskHumanAsync(
            SessionId sessionId,
            string question,
            IReadOnlyList<HumanQuestionOption>? options,
            bool allowFreeText,
            CancellationToken ct = default)
        {
            SessionRuntime runtime = RequireSession(sessionId);
            List<InteractionOption> mapped = options is { Count: > 0 }
                ? [.. options.Select(static o => new InteractionOption(o.Id, o.Label, o.Description))]
                : [];
            string interactionId = await runtime.RegisterYieldInteractionAsync(
                "question",
                question,
                payloadJson: null,
                mapped,
                ct).ConfigureAwait(false);

            return new HumanGateYieldResult(
                interactionId,
                string.Concat(WorkerMcpServer.YieldWaitPrefix, " Pending human reply. End turn cleanly now."));
        }

        public async Task<HumanGateYieldResult> SubmitPlanAsync(
            SessionId sessionId,
            string title,
            string planMarkdown,
            string? taskDagJson,
            CancellationToken ct = default)
        {
            SessionRuntime runtime = RequireSession(sessionId);
            string interactionId = await runtime.RegisterYieldInteractionAsync(
                "plan_approval",
                title,
                payloadJson: planMarkdown,
                options: null,
                ct).ConfigureAwait(false);

            return new HumanGateYieldResult(
                interactionId,
                string.Concat(WorkerMcpServer.YieldWaitPrefix, " Pending plan approval. End turn cleanly now."));
        }

        public async Task<HumanGateYieldResult> RequestApprovalAsync(
            SessionId sessionId,
            string action,
            string detailsJson,
            CancellationToken ct = default)
        {
            SessionRuntime runtime = RequireSession(sessionId);
            string interactionId = await runtime.RegisterYieldInteractionAsync(
                "approval",
                action,
                payloadJson: detailsJson,
                options: null,
                ct).ConfigureAwait(false);

            return new HumanGateYieldResult(
                interactionId,
                string.Concat(WorkerMcpServer.YieldWaitPrefix, " Pending approval. End turn cleanly now."));
        }

        public Task<SpawnSubagentResult> SpawnSubagentAsync(
            SessionId parentSessionId,
            SpawnSubagentRequest request,
            CancellationToken ct = default) =>
            owner._subagentHandler.SpawnSubagentAsync(parentSessionId, request, ct);

        public Task<ForkSubagentResult> ForkSubagentAsync(
            SessionId parentSessionId,
            string branchName,
            string taskPrompt,
            CancellationToken ct = default) =>
            owner._subagentHandler.ForkSubagentAsync(parentSessionId, branchName, taskPrompt, ct);

        public Task<ParallelSpawnResult> SpawnParallelAsync(
            SessionId parentSessionId,
            IReadOnlyList<ParallelTaskSpec> tasks,
            string joinPolicy,
            int? quorum,
            CancellationToken ct = default) =>
            owner._subagentHandler.SpawnParallelAsync(parentSessionId, tasks, joinPolicy, quorum, ct);

        public Task<string> AwaitSubagentsAsync(
            SessionId parentSessionId,
            IReadOnlyList<string> childIds,
            CancellationToken ct = default) =>
            owner._subagentHandler.AwaitSubagentsAsync(parentSessionId, childIds, ct);

        internal async Task<SpawnSubagentResult> CreateChildSessionAsync(
            SessionId parentSessionId,
            SpawnSubagentRequest request,
            CancellationToken ct)
        {
            SessionRuntime parent = RequireSession(parentSessionId);
            IAgentSession child = await owner.CreateSessionAsync(
                new AgentSessionOptions
                {
                    Agent = request.Agent,
                    WorkingDirectory = owner._defaultWorkingDirectory,
                    ParentSessionId = parentSessionId,
                    RunId = parent.CurrentSnapshot.RunId,
                    Depth = parent.CurrentSnapshot.Depth + 1,
                },
                ct).ConfigureAwait(false);

            string childRunId = child.CurrentSnapshot.RunId?.Value ?? string.Concat("run-", Guid.NewGuid().ToString("N"));
            return new SpawnSubagentResult(childRunId, child.Id.Value);
        }

        internal async Task<ForkSubagentResult> ForkChildSessionAsync(
            SessionId parentSessionId,
            string branchName,
            string taskPrompt,
            CancellationToken ct)
        {
            SessionRuntime parent = RequireSession(parentSessionId);
            IAgentSession child = await parent.ForkAsync(
                new SessionForkOptions { BranchName = branchName },
                ct).ConfigureAwait(false);
            return new ForkSubagentResult(child.Id.Value);
        }

        internal async Task<string> RegisterSubagentWaitAsync(
            SessionId parentSessionId,
            IReadOnlyList<string> childIds,
            CancellationToken ct)
        {
            SessionRuntime runtime = RequireSession(parentSessionId);
            string payloadJson = SerializeStringArray(childIds);
            _ = await runtime.RegisterYieldInteractionAsync(
                "subagent_wait",
                "Waiting for subagents",
                payloadJson,
                options: null,
                ct).ConfigureAwait(false);

            return string.Concat(WorkerMcpServer.YieldWaitPrefix, " Pending subagent completion. End turn cleanly now.");
        }

        private SessionRuntime RequireSession(SessionId sessionId)
        {
            if (owner.TryGetSession(sessionId, out SessionRuntime? runtime) && runtime is not null)
            {
                return runtime;
            }

            throw new SessionNotFoundException(sessionId);
        }

        private static string SerializeStringArray(IReadOnlyList<string> values)
        {
            ArrayBufferWriter<byte> buffer = new();
            using (Utf8JsonWriter writer = new(buffer))
            {
                writer.WriteStartArray();
                foreach (string value in values)
                {
                    writer.WriteStringValue(value);
                }

                writer.WriteEndArray();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }
}
