using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Mcp;
using AgentSdk.Session;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Manages real live multi-harness sessions for the interactive Arena tab using
/// <see cref="DirectAgentClient"/> and <see cref="DemoModelGuardrail"/>.
/// </summary>
internal sealed class LiveArenaService(
    ICapabilityRegistry registry,
    DemoEventBus eventBus,
    TimeProvider timeProvider) : IAsyncDisposable
{
    private static readonly TimeSpan PerTurnTimeout = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, ManagedArenaSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private WorkerMcpServer? _mcpServer;
    private DirectAgentClient? _client;
    private string? _scratchRoot;
    private string? _repoDir;
    private string? _stateDir;

    public IReadOnlyList<ArenaSessionView> GetSessions() =>
        [.. _sessions.Values.OrderBy(static s => s.CreatedAtUtc).Select(static s => s.Snapshot())];

    public async Task<IReadOnlyList<ArenaSessionView>> LaunchSessionsAsync(
        ArenaLaunchRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new InvalidOperationException("Prompt must not be empty.");
        }

        IReadOnlyList<string> providers = request.Providers.Count > 0
            ? request.Providers
            : ["antigravity", "grok"];

        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        List<ManagedArenaSession> launched = [];
        List<Task> turnTasks = [];

        foreach (string rawProvider in providers.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AgentProviderId provider = new(rawProvider.Trim().ToLowerInvariant());
            string model = DemoModelGuardrail.GetDefaultModel(provider);
            DemoModelGuardrail.ValidateOrThrow(provider, model, DemoModelGuardrail.RequiredEffort);

            ManagedArenaSession? managed = await CreateManagedSessionAsync(provider, model, ct).ConfigureAwait(false);
            if (managed is not null)
            {
                launched.Add(managed);
                turnTasks.Add(RunTurnBackgroundAsync(managed, request.Prompt.Trim()));
            }
        }

        _ = Task.WhenAll(turnTasks);
        return [.. launched.Select(static s => s.Snapshot())];
    }

    public Task<ArenaSessionView> SendFollowUpAsync(string sessionId, string prompt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new InvalidOperationException("Prompt must not be empty.");
        }

        ManagedArenaSession managed = GetRequired(sessionId);
        ct.ThrowIfCancellationRequested();
        _ = RunTurnBackgroundAsync(managed, prompt.Trim());
        return Task.FromResult(managed.Snapshot());
    }

    public async Task<ArenaSessionView> SleepSessionAsync(string sessionId, CancellationToken ct)
    {
        ManagedArenaSession managed = GetRequired(sessionId);
        await managed.Session.SleepAsync(ct).ConfigureAwait(false);
        managed.State = "AsleepIdle (0 MB RAM)";
        managed.StatusNote = "Session hibernated; checkpoint preserved for zero-RAM resume.";
        BroadcastSession(managed);
        eventBus.PublishLog(
            "SessionLifecycle",
            managed.Provider.Value,
            managed.SessionId,
            null,
            JsonSerializer.Serialize(new { action = "sleep", state = managed.State }));
        return managed.Snapshot();
    }

    public async Task<ArenaSessionView> ForkSessionAsync(string sessionId, CancellationToken ct)
    {
        ManagedArenaSession parent = GetRequired(sessionId);
        if (!parent.Session.Capabilities.SupportsFork)
        {
            throw new InvalidOperationException($"Provider '{parent.Provider}' does not support fork.");
        }

        if (!string.Equals(parent.Session.CurrentSnapshot.State.ToString(), nameof(SessionState.AsleepIdle), StringComparison.Ordinal))
        {
            await parent.Session.SleepAsync(ct).ConfigureAwait(false);
            parent.State = "AsleepIdle (0 MB RAM)";
            BroadcastSession(parent);
        }

        IAgentSession forked = await parent.Session
            .ForkAsync(new SessionForkOptions { BranchName = "demo-fork" }, ct)
            .ConfigureAwait(false);

        ManagedArenaSession child = new(
            forked,
            parent.Provider,
            parent.Model,
            parent.SessionId,
            forked.CurrentSnapshot.Depth,
            timeProvider.GetUtcNow())
        {
            State = "AsleepIdle (Forked)",
            StatusNote = $"Forked from {parent.SessionId} without re-paying parent context.",
            TranscriptText = parent.TranscriptText,
        };

        _sessions[child.SessionId] = child;
        BroadcastSession(child);
        eventBus.PublishLog(
            "SessionLifecycle",
            child.Provider.Value,
            child.SessionId,
            null,
            JsonSerializer.Serialize(new { action = "fork", parentSessionId = parent.SessionId, depth = child.Depth }));
        return child.Snapshot();
    }

    public async Task CloseSessionAsync(string sessionId, CancellationToken ct)
    {
        if (_sessions.TryRemove(sessionId, out ManagedArenaSession? managed))
        {
            ct.ThrowIfCancellationRequested();
            await managed.DisposeAsync().ConfigureAwait(false);
            eventBus.Publish(new DemoSseEvent(
                "session_removed",
                timeProvider.GetUtcNow(),
                sessionId,
                null,
                managed.Provider.Value,
                null,
                null,
                null,
                null,
                null));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (ManagedArenaSession managed in _sessions.Values)
        {
            await managed.DisposeAsync().ConfigureAwait(false);
        }

        _sessions.Clear();

        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }

        if (_mcpServer is not null)
        {
            await _mcpServer.DisposeAsync().ConfigureAwait(false);
            _mcpServer = null;
        }

        if (_scratchRoot is not null)
        {
            DemoWorkspaceHelper.TryDeleteDirectory(_scratchRoot);
            _scratchRoot = null;
        }

        _initLock.Dispose();
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_client is not null)
        {
            return;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                return;
            }

            _scratchRoot = await DemoWorkspaceHelper.CreateSeededGitRepoAsync("agentsdk-demo-arena", ct)
                .ConfigureAwait(false);
            _repoDir = Path.Combine(_scratchRoot, "repo");
            _stateDir = Path.Combine(_scratchRoot, "state");
            Directory.CreateDirectory(_stateDir);

            _mcpServer = new WorkerMcpServer();
            await _mcpServer.StartAsync(ct).ConfigureAwait(false);

            _client = new DirectAgentClient(new DirectAgentClientOptions
            {
                CapabilityRegistry = registry,
                McpServer = _mcpServer,
                Drivers =
                [
                    DemoModelGuardrail.CreateDriver(AgentProviderId.Antigravity, timeProvider),
                    DemoModelGuardrail.CreateDriver(AgentProviderId.Grok, timeProvider),
                    DemoModelGuardrail.CreateDriver(AgentProviderId.Claude, timeProvider),
                ],
                SessionStateRootDirectory = _stateDir,
                DefaultWorkingDirectory = _repoDir,
                DefaultIdleSleepTimeout = TimeSpan.FromMinutes(10),
                TimeProvider = timeProvider,
            });
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<ManagedArenaSession?> CreateManagedSessionAsync(
        AgentProviderId provider,
        string model,
        CancellationToken ct)
    {
        SessionId sessionId = new(string.Concat("arena-", provider.Value, "-", Guid.NewGuid().ToString("N")[..8]));
        if (!DemoModelGuardrail.StageIsolatedAuthFile(provider, _stateDir!, sessionId))
        {
            eventBus.PublishLog(
                "AuthMissing",
                provider.Value,
                sessionId.Value,
                null,
                JsonSerializer.Serialize(new { provider = provider.Value, message = "Host auth file not present." }));
            return null;
        }

        IAgentSession session = await _client!.CreateSessionAsync(
            new AgentSessionOptions
            {
                SessionId = sessionId,
                Agent = DemoCapabilityCatalog.ArenaAgentSlug,
                ProviderOverride = provider,
                ModelOverride = model,
                EffortOverride = DemoModelGuardrail.RequiredEffort,
                WorkingDirectory = _repoDir!,
            },
            ct).ConfigureAwait(false);

        ManagedArenaSession managed = new(session, provider, model, parentSessionId: null, depth: 0, timeProvider.GetUtcNow())
        {
            State = "Warm",
            StatusNote = "Isolated session created in scratch git workspace.",
        };

        _sessions[managed.SessionId] = managed;
        BroadcastSession(managed);
        return managed;
    }

    private async Task RunTurnBackgroundAsync(ManagedArenaSession managed, string prompt)
    {
        if (!await managed.TurnLock.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        Stopwatch sw = Stopwatch.StartNew();
        StringBuilder diagnostics = new();
        bool sawDelta = false;
        managed.IsBusy = true;
        managed.State = "RunningTurn";
        managed.StatusNote = $"Turn {managed.TurnCount + 1} streaming…";
        if (managed.TurnCount > 0)
        {
            managed.AppendText($"\n\n--- Turn {managed.TurnCount + 1}: {prompt} ---\n");
        }

        BroadcastSession(managed);

        try
        {
            using CancellationTokenSource turnCts = new(PerTurnTimeout);
            await foreach (AgentEvent evt in managed.Session
                .StreamTurnAsync(prompt, options: null, turnCts.Token)
                .ConfigureAwait(false))
            {
                HandleAgentEvent(managed, evt, diagnostics, ref sawDelta);
            }

            sw.Stop();
            FinalizeTurnSuccess(managed, diagnostics.ToString(), sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HandleTurnFailure(managed, ex.Message);
        }
        catch (OperationCanceledException)
        {
            managed.State = "Timeout";
            managed.StatusNote = "Turn exceeded 60s demo timeout.";
        }
        finally
        {
            managed.IsBusy = false;
            managed.TurnLock.Release();
            BroadcastSession(managed);
        }
    }

    private static void FinalizeTurnSuccess(ManagedArenaSession managed, string diagnostics, double elapsedMs)
    {
        managed.TurnCount++;
        managed.LastTurnMs = elapsedMs;
        SyncUsage(managed);

        if (managed.Provider == AgentProviderId.Claude &&
            DemoModelGuardrail.IsClaudeAuthExpired(diagnostics) &&
            string.IsNullOrWhiteSpace(managed.TranscriptText))
        {
            managed.State = "auth_expired";
            managed.StatusNote = "Claude host OAuth token expired; run 'claude /login' to refresh.";
            return;
        }

        managed.State = "Warm";
        managed.StatusNote = $"Turn {managed.TurnCount} complete ({managed.LastTurnMs:0} ms).";
    }

    private static void HandleTurnFailure(ManagedArenaSession managed, string message)
    {
        if (managed.Provider == AgentProviderId.Claude && DemoModelGuardrail.IsClaudeAuthExpired(message))
        {
            managed.State = "auth_expired";
            managed.StatusNote = "Claude host OAuth token expired; run 'claude /login' to refresh.";
            return;
        }

        managed.State = "Error";
        managed.StatusNote = message;
    }

    private void HandleAgentEvent(
        ManagedArenaSession managed,
        AgentEvent evt,
        StringBuilder diagnostics,
        ref bool sawDelta)
    {
        switch (evt)
        {
            case ContentDeltaEvent delta:
                sawDelta = true;
                managed.AppendText(delta.DeltaText);
                eventBus.Publish(new DemoSseEvent(
                    "arena_delta",
                    timeProvider.GetUtcNow(),
                    managed.SessionId,
                    null,
                    managed.Provider.Value,
                    delta.DeltaText,
                    null,
                    null,
                    null,
                    null));
                break;

            case TranscriptItemEvent item when
                !sawDelta &&
                string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal) &&
                item.IsCompleted &&
                !string.IsNullOrEmpty(item.Text):
                managed.AppendText(item.Text);
                break;

            case UsageObservedEvent:
                SyncUsage(managed);
                BroadcastSession(managed);
                break;

            case NoticeEvent notice:
                diagnostics.AppendLine(notice.Message);
                break;

            case TurnEvent turn when turn.IsCompleted && !string.IsNullOrEmpty(turn.StopReason):
                diagnostics.AppendLine(turn.StopReason);
                break;
        }

        if (evt is not ContentDeltaEvent)
        {
            string json = JsonSerializer.Serialize(evt, AgentSdkJsonContext.Default.AgentEvent);
            eventBus.PublishLog(evt.GetType().Name, managed.Provider.Value, managed.SessionId, null, json);
        }
    }

    private static void SyncUsage(ManagedArenaSession managed)
    {
        SessionSnapshot snap = managed.Session.CurrentSnapshot;
        managed.InputTokens = (long)snap.TotalInputTokens;
        managed.OutputTokens = (long)snap.TotalOutputTokens;
        managed.CachedReadTokens = (long)snap.TotalCacheReadTokens;
    }

    private void BroadcastSession(ManagedArenaSession managed) =>
        eventBus.Publish(new DemoSseEvent(
            "arena_session",
            timeProvider.GetUtcNow(),
            managed.SessionId,
            null,
            managed.Provider.Value,
            null,
            managed.Snapshot(),
            null,
            null,
            null));

    private ManagedArenaSession GetRequired(string sessionId) =>
        _sessions.TryGetValue(sessionId, out ManagedArenaSession? managed)
            ? managed
            : throw new KeyNotFoundException($"Unknown arena session '{sessionId}'.");

    private sealed class ManagedArenaSession(
        IAgentSession session,
        AgentProviderId provider,
        string model,
        string? parentSessionId,
        int depth,
        DateTimeOffset createdAtUtc) : IAsyncDisposable
    {
        private readonly Lock _textLock = new();
        private readonly StringBuilder _transcript = new();

        public IAgentSession Session { get; } = session;
        public string SessionId { get; } = session.Id.Value;
        public AgentProviderId Provider { get; } = provider;
        public string Model { get; } = model;
        public string? ParentSessionId { get; } = parentSessionId;
        public int Depth { get; } = depth;
        public DateTimeOffset CreatedAtUtc { get; } = createdAtUtc;
        public SemaphoreSlim TurnLock { get; } = new(1, 1);

        public string State { get; set; } = "Warm";
        public string? StatusNote { get; set; }
        public int TurnCount { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CachedReadTokens { get; set; }
        public double LastTurnMs { get; set; }
        public bool IsBusy { get; set; }

        public string TranscriptText
        {
            get
            {
                lock (_textLock)
                {
                    return _transcript.ToString();
                }
            }
            set
            {
                lock (_textLock)
                {
                    _transcript.Clear();
                    _transcript.Append(value);
                }
            }
        }

        public void AppendText(string chunk)
        {
            lock (_textLock)
            {
                _transcript.Append(chunk);
            }
        }

        public ArenaSessionView Snapshot() => new(
            SessionId,
            Provider.Value,
            Model,
            "low",
            State,
            ParentSessionId,
            Depth,
            TurnCount,
            InputTokens,
            OutputTokens,
            CachedReadTokens,
            LastTurnMs,
            TranscriptText,
            StatusNote,
            Session.Capabilities.SupportsFork,
            IsBusy);

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync().ConfigureAwait(false);
            TurnLock.Dispose();
        }
    }
}
