using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Accounts;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Interactive sandbox exercising <see cref="InMemoryAccountPool"/>, <see cref="InMemoryAccountCredentialStore"/>,
/// <see cref="SingleFlightOAuthRefreshCoordinator"/>, and <see cref="SessionRuntime"/> failover guards
/// with zero real credentials or external network calls.
/// </summary>
internal sealed class AccountPoolLabService : IDisposable
{
    private const double SoftThresholdFraction = 0.80;
    private const double SoftThresholdPercent = 80.0;
    private const int MaxLogEntries = 40;
    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FiveHourWindowReset = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan SevenDayWindowReset = TimeSpan.FromDays(5);
    private static readonly DateTimeOffset InitialSimulatedUtc = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static readonly SeedAccount[] SeededAccounts =
    [
        new(AgentProviderId.Claude, new("acct-primary"), "setup-token · Zero-Disk FD Pipe", AccountAuthKind.StaticOAuthToken, PreferFd: true, AuthCommand: null, 0.42, 0.28),
        new(AgentProviderId.Claude, new("acct-secondary"), "setup-token · Zero-Disk FD Pipe", AccountAuthKind.StaticOAuthToken, PreferFd: true, AuthCommand: null, 0.15, 0.18),
        new(AgentProviderId.Claude, new("acct-burst"), "CLAUDE_CONFIG_DIR Profile", AccountAuthKind.ManagedProfileDirectory, PreferFd: false, AuthCommand: null, 0.08, 0.12),
        new(AgentProviderId.Grok, new("grok-main"), "GROK_HOME + auth_provider_command", AccountAuthKind.ManagedProfileDirectory, PreferFd: false, AuthCommand: "demo-token-helper", 0.22, 0.10),
        new(AgentProviderId.Grok, new("grok-backup"), "GROK_HOME Profile", AccountAuthKind.ManagedProfileDirectory, PreferFd: false, AuthCommand: null, 0.05, 0.06),
    ];

    private static readonly Dictionary<(string Provider, string AccountId), string> AuthLabels =
        SeededAccounts.ToDictionary(
            static a => (a.Provider.Value, a.AccountId.Value),
            static a => a.AuthModeLabel);

    private readonly DemoEventBus _eventBus;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private readonly ManualClock _clock = new(InitialSimulatedUtc);
    private readonly List<string> _actionLog = [];

    private InMemoryAccountPool _pool = null!;
    private InMemoryAccountCredentialStore _store = null!;
    private SingleFlightOAuthRefreshCoordinator _coordinator = null!;
    private int _selectionCount;
    private int _failoverCount;
    private int _sessionCounter;

    public AccountPoolLabService(DemoEventBus eventBus)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        _eventBus = eventBus;
        lock (_gate)
        {
            SeedLocked();
        }
    }

    public AccountPoolDashboardDto GetDashboard()
    {
        lock (_gate)
        {
            return BuildDashboardLocked();
        }
    }

    public async Task<AccountPoolDashboardDto> RunActionAsync(
        AccountPoolActionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _actionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string normalizedAction = request.Action?.Trim().ToLowerInvariant() ?? string.Empty;
            ActionOutcome outcome = normalizedAction switch
            {
                "burst" => RunBurstAcquire(),
                "pre_output_429" => await RunPreOutputFailoverAsync(ct).ConfigureAwait(false),
                "post_output_429" => await RunPostOutputGuardAsync(ct).ConfigureAwait(false),
                "refresh_race" => await RunRefreshRaceAsync(ct).ConfigureAwait(false),
                "advance_hour" => RunAdvanceHour(),
                "toggle_pause" => RunTogglePause(request.Provider, request.AccountId),
                "reset" => RunReset(),
                _ => throw new InvalidOperationException($"Unknown account pool action '{request.Action}'."),
            };

            PublishEvent(normalizedAction, outcome.Provider, outcome.Summary, outcome.Snapshot);
            return outcome.Snapshot;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    public void Dispose() => _actionGate.Dispose();

    private ActionOutcome RunBurstAcquire()
    {
        lock (_gate)
        {
            List<AccountLease> leases = [];
            List<string> pickedIds = [];
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    if (_pool.TryAcquire(AgentProviderId.Claude, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease, out _)
                        && lease is not null)
                    {
                        leases.Add(lease);
                        pickedIds.Add(lease.AccountId.Value);
                        _selectionCount++;
                    }
                    else
                    {
                        pickedIds.Add("<exhausted>");
                    }
                }

                string inflightSummary = string.Join(
                    ", ",
                    _pool.GetSnapshot(AgentProviderId.Claude)
                        .Where(static e => e.InFlightLaunches > 0)
                        .Select(static e => $"{e.AccountId.Value}:{e.InFlightLaunches}"));

                string summary = $"Burst acquired 4 claude leases: [{string.Join(" -> ", pickedIds)}] (in-flight: {inflightSummary}). Leases released.";
                AppendLogLocked(summary);
                return new ActionOutcome(AgentProviderId.Claude.Value, summary, BuildDashboardLocked());
            }
            finally
            {
                foreach (AccountLease lease in leases)
                {
                    _pool.Release(lease);
                }
            }
        }
    }

    private async Task<ActionOutcome> RunPreOutputFailoverAsync(CancellationToken ct)
    {
        (InMemoryAccountPool pool, InMemoryAccountCredentialStore store, int seq) = CaptureRuntimeDeps();
        string tempRoot = CreateTempDirectory();
        try
        {
            int attempt = 0;
            DemoQuotaHarnessDriver driver = new(
                AgentProviderId.Claude,
                (sessionId, lineNo, ts) =>
                {
                    int current = Interlocked.Increment(ref attempt);
                    return current == 1
                        ? [CreateQuotaEvent(sessionId, AgentProviderId.Claude, new("placeholder"), "rejected", "5h", 1.0, ts + DefaultCooldown, $"q-pre-{lineNo}")]
                        : BuildSuccessTurnEvents(sessionId, lineNo, ts, "Recovered seamlessly on healthy sibling.");
                });

            TurnResult result = await ExecuteTurnAsync(tempRoot, pool, store, driver, $"lab-pre-{seq}", ct).ConfigureAwait(false);
            string summary = FormatPreOutputSummary(driver.PlannedSpecs, result);
            lock (_gate)
            {
                _selectionCount += driver.PlannedSpecs.Count;
                if (result.Outcome == TurnOutcome.Success && driver.PlannedSpecs.Count >= 2)
                {
                    _failoverCount++;
                }

                AppendLogLocked(summary);
                return new ActionOutcome(AgentProviderId.Claude.Value, summary, BuildDashboardLocked());
            }
        }
        catch (QuotaExceededException ex)
        {
            return RecordExhausted("Pre-output 429 demo", ex);
        }
        finally
        {
            DemoWorkspaceHelper.TryDeleteDirectory(tempRoot);
        }
    }

    private async Task<ActionOutcome> RunPostOutputGuardAsync(CancellationToken ct)
    {
        (InMemoryAccountPool pool, InMemoryAccountCredentialStore store, int seq) = CaptureRuntimeDeps();
        string tempRoot = CreateTempDirectory();
        try
        {
            DemoQuotaHarnessDriver driver = new(
                AgentProviderId.Claude,
                (sessionId, lineNo, ts) =>
                [
                    new TurnEvent { SessionId = sessionId, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = false, EventId = $"ts-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                    new ContentDeltaEvent { SessionId = sessionId, JournalEpoch = "j1", ItemId = $"i-{lineNo}", ByteOffset = 0, DeltaText = "partial-output-", EventId = $"d-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                    CreateQuotaEvent(sessionId, AgentProviderId.Claude, new("placeholder"), "rejected", "5h", 1.0, ts + DefaultCooldown, $"q-post-{lineNo}"),
                ]);

            TurnResult result = await ExecuteTurnAsync(tempRoot, pool, store, driver, $"lab-post-{seq}", ct).ConfigureAwait(false);
            string picked = driver.PlannedSpecs.Count > 0 ? driver.PlannedSpecs[0].AccountId?.Value ?? "none" : "none";
            string summary = $"Post-output 429 on '{picked}' blocked silent replay: Outcome={result.Outcome}, Attempts={driver.PlannedSpecs.Count}.";
            lock (_gate)
            {
                _selectionCount += driver.PlannedSpecs.Count;
                AppendLogLocked(summary);
                return new ActionOutcome(AgentProviderId.Claude.Value, summary, BuildDashboardLocked());
            }
        }
        catch (QuotaExceededException ex)
        {
            return RecordExhausted("Post-output 429 demo", ex);
        }
        finally
        {
            DemoWorkspaceHelper.TryDeleteDirectory(tempRoot);
        }
    }

    private async Task<ActionOutcome> RunRefreshRaceAsync(CancellationToken ct)
    {
        SingleFlightOAuthRefreshCoordinator coordinator;
        lock (_gate)
        {
            coordinator = _coordinator;
        }

        AccountId targetAccount = new("acct-primary");
        int delegateCalls = 0;

        Task<OAuthRefreshResult>[] raceTasks = new Task<OAuthRefreshResult>[5];
        for (int i = 0; i < raceTasks.Length; i++)
        {
            raceTasks[i] = Task.Run(
                () => coordinator.RefreshSingleFlightAsync(
                    AgentProviderId.Claude,
                    targetAccount,
                    async (current, token) =>
                    {
                        Interlocked.Increment(ref delegateCalls);
                        await Task.Delay(60, token).ConfigureAwait(false);
                        AccountAuthMaterial updated = BuildSyntheticMaterial(
                            AgentProviderId.Claude,
                            targetAccount,
                            AccountAuthKind.StaticOAuthToken,
                            preferFd: true,
                            authCommand: null,
                            expiresAtUtc: _clock.GetUtcNow().AddHours(8));
                        return new OAuthRefreshResult(
                            OAuthRefreshStatus.Refreshed,
                            updated with { VersionTag = current?.VersionTag });
                    },
                    ct),
                ct);
        }

        OAuthRefreshResult[] results = await Task.WhenAll(raceTasks).ConfigureAwait(false);
        int refreshed = results.Count(static r => r.Status == OAuthRefreshStatus.Refreshed);
        int adopted = results.Count(static r => r.Status == OAuthRefreshStatus.AdoptedExisting);
        string latestVersion = results.Select(static r => r.Material?.VersionTag).FirstOrDefault(static v => v is not null) ?? "n/a";
        string summary = $"Single-flight OAuth race (5 callers on acct-primary): {refreshed} Refreshed + {adopted} AdoptedExisting (delegate calls: {delegateCalls}, version: {latestVersion}).";

        lock (_gate)
        {
            AppendLogLocked(summary);
            return new ActionOutcome(AgentProviderId.Claude.Value, summary, BuildDashboardLocked());
        }
    }

    private ActionOutcome RunAdvanceHour()
    {
        lock (_gate)
        {
            IReadOnlyList<AccountPoolEntry> before = _pool.GetSnapshot();
            int coolingBefore = before.Count(static e => e.Status == AccountStatus.CoolingDown);

            _clock.Advance(TimeSpan.FromHours(1));

            IReadOnlyList<AccountPoolEntry> after = _pool.GetSnapshot();
            int coolingAfter = after.Count(static e => e.Status == AccountStatus.CoolingDown);
            int expiredCooldowns = Math.Max(0, coolingBefore - coolingAfter);
            string summary = $"Advanced clock +1h to {_clock.GetUtcNow():yyyy-MM-dd HH:mm:ss}Z ({expiredCooldowns} cooldown(s) expired, expired 5h windows read 0%).";
            AppendLogLocked(summary);
            return new ActionOutcome(null, summary, BuildDashboardLocked());
        }
    }

    private ActionOutcome RunTogglePause(string? rawProvider, string? rawAccountId)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(rawProvider) || string.IsNullOrWhiteSpace(rawAccountId))
            {
                string missing = "toggle_pause ignored: both provider and accountId are required.";
                AppendLogLocked(missing);
                return new ActionOutcome(null, missing, BuildDashboardLocked());
            }

            AgentProviderId provider = new(rawProvider.Trim().ToLowerInvariant());
            AccountId accountId = new(rawAccountId.Trim());
            AccountPoolEntry? existing = _pool.GetSnapshot(provider)
                .FirstOrDefault(e => string.Equals(e.AccountId.Value, accountId.Value, StringComparison.Ordinal));

            if (existing is null)
            {
                string unknown = $"toggle_pause ignored: account '{provider.Value}/{accountId.Value}' not found.";
                AppendLogLocked(unknown);
                return new ActionOutcome(provider.Value, unknown, BuildDashboardLocked());
            }

            AccountStatus nextStatus = existing.Status == AccountStatus.Paused
                ? AccountStatus.Ready
                : AccountStatus.Paused;
            _pool.SetAccountStatus(provider, accountId, nextStatus);
            string summary = $"Set '{provider.Value}/{accountId.Value}' status to {nextStatus}.";
            AppendLogLocked(summary);
            return new ActionOutcome(provider.Value, summary, BuildDashboardLocked());
        }
    }

    private ActionOutcome RunReset()
    {
        lock (_gate)
        {
            SeedLocked();
            string summary = $"Lab reset to initial state at {_clock.GetUtcNow():yyyy-MM-dd HH:mm:ss}Z.";
            AppendLogLocked(summary);
            return new ActionOutcome(null, summary, BuildDashboardLocked());
        }
    }

    private void SeedLocked()
    {
        _clock.Reset(InitialSimulatedUtc);
        _pool = new InMemoryAccountPool(
            new AccountPoolOptions
            {
                SoftUtilizationThreshold = SoftThresholdFraction,
                DefaultCooldownDuration = DefaultCooldown,
                MaxConcurrentSessionsPerAccount = 4,
                ResetRecoveryJitterMax = TimeSpan.Zero,
            },
            _clock);
        _store = new InMemoryAccountCredentialStore();
        _coordinator = new SingleFlightOAuthRefreshCoordinator(_store);
        _selectionCount = 0;
        _failoverCount = 0;
        _actionLog.Clear();

        DateTimeOffset now = _clock.GetUtcNow();
        foreach (SeedAccount seed in SeededAccounts)
        {
            _pool.RegisterAccount(seed.Provider, seed.AccountId);
            _pool.RecordQuotaObservation(CreateQuotaEvent(
                new SessionId("seed"),
                seed.Provider,
                seed.AccountId,
                "allowed",
                "5h",
                seed.FiveHourUtilization,
                now + FiveHourWindowReset,
                $"seed-5h-{seed.Provider.Value}-{seed.AccountId.Value}"));
            _pool.RecordQuotaObservation(CreateQuotaEvent(
                new SessionId("seed"),
                seed.Provider,
                seed.AccountId,
                "allowed",
                "7d",
                seed.SevenDayUtilization,
                now + SevenDayWindowReset,
                $"seed-7d-{seed.Provider.Value}-{seed.AccountId.Value}"));
            _store.Set(BuildSyntheticMaterial(
                seed.Provider,
                seed.AccountId,
                seed.AuthKind,
                seed.PreferFd,
                seed.AuthCommand,
                now.AddHours(8)));
        }

        AppendLogLocked($"Seeded {SeededAccounts.Length} accounts across claude & grok (soft cap {SoftThresholdPercent:0}%).");
    }

    private (InMemoryAccountPool Pool, InMemoryAccountCredentialStore Store, int Seq) CaptureRuntimeDeps()
    {
        lock (_gate)
        {
            return (_pool, _store, ++_sessionCounter);
        }
    }

    private ActionOutcome RecordExhausted(string label, QuotaExceededException ex)
    {
        lock (_gate)
        {
            string summary = $"{label} skipped: {ex.Message}";
            AppendLogLocked(summary);
            return new ActionOutcome(AgentProviderId.Claude.Value, summary, BuildDashboardLocked());
        }
    }

    private async Task<TurnResult> ExecuteTurnAsync(
        string tempRoot,
        InMemoryAccountPool pool,
        InMemoryAccountCredentialStore store,
        DemoQuotaHarnessDriver driver,
        string sessionIdValue,
        CancellationToken ct)
    {
        FakeProcessHost host = new(
            _clock,
            static _ => new FakeProcessSessionScript
            {
                ExitAfterInitialOutput = false,
                StdinResponder = static (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
            });

        InMemorySessionStore sessionStore = new();
        SessionId sessionId = new(sessionIdValue);
        SessionRuntime runtime = new(new SessionRuntimeOptions
        {
            InitialSnapshot = new SessionSnapshot
            {
                SessionId = sessionId,
                Provider = AgentProviderId.Claude,
                State = SessionState.AsleepIdle,
                UpdatedAtUtc = _clock.GetUtcNow(),
                LastSequence = 0,
            },
            Driver = driver,
            ProcessHost = host,
            Journal = sessionStore,
            Registry = sessionStore,
            PermissionPolicy = new CompiledToolPermissionPolicy(
                new ToolPolicySpec(),
                tempRoot,
                new ToolPolicyCompiler(),
                AgentProviderId.Claude),
            WorkingDirectory = tempRoot,
            ConfigDirectory = Path.Combine(tempRoot, sessionIdValue, "config"),
            TempDirectory = Path.Combine(tempRoot, sessionIdValue, "tmp"),
            SystemPromptSnapshot = "Account Pool Lab demo turn.",
            AccountPool = pool,
            AccountCredentialStore = store,
            AllowPreOutputAccountFailover = true,
            TimeProvider = _clock,
            SessionStateRootDirectory = tempRoot,
        });

        await using (runtime.ConfigureAwait(false))
        {
            return await runtime.SendAsync("Run quota guard check.", options: null, ct).ConfigureAwait(false);
        }
    }

    private AccountPoolDashboardDto BuildDashboardLocked()
    {
        DateTimeOffset nowUtc = _clock.GetUtcNow();
        IReadOnlyList<AccountPoolEntry> entries = _pool.GetSnapshot();
        List<AccountSlotViewDto> slots = new(entries.Count);

        foreach (AccountPoolEntry entry in entries)
        {
            string label = AuthLabels.TryGetValue((entry.Provider.Value, entry.AccountId.Value), out string? found)
                ? found
                : "Managed Slot";
            double fiveHourPct = ComputeEffectivePercent(entry.Quota?.FiveHourUtilization, entry.Quota?.FiveHourResetsAtUtc, nowUtc);
            double sevenDayPct = ComputeEffectivePercent(entry.Quota?.SevenDayUtilization, entry.Quota?.SevenDayResetsAtUtc, nowUtc);

            slots.Add(new AccountSlotViewDto(
                Provider: entry.Provider.Value,
                AccountId: entry.AccountId.Value,
                AuthModeLabel: label,
                Status: entry.Status.ToString(),
                FiveHourPct: fiveHourPct,
                SevenDayPct: sevenDayPct,
                ActiveSessions: entry.ActiveSessions,
                InFlightLaunches: entry.InFlightLaunches,
                CooldownUntilUtc: entry.Cooldown?.BlockedUntilUtc,
                LastPickedAtUtc: entry.LastPickedAtUtc));
        }

        return new AccountPoolDashboardDto(
            SimulatedNowUtc: nowUtc,
            SoftThresholdPct: SoftThresholdPercent,
            SelectionCount: _selectionCount,
            FailoverCount: _failoverCount,
            Accounts: slots,
            ActionLog: [.. _actionLog]);
    }

    private void AppendLogLocked(string message)
    {
        string timestamp = _clock.GetUtcNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _actionLog.Add($"[{timestamp}Z] {message}");
        while (_actionLog.Count > MaxLogEntries)
        {
            _actionLog.RemoveAt(0);
        }
    }

    private void PublishEvent(string action, string? provider, string summary, AccountPoolDashboardDto snapshot)
    {
        string payloadJson = BuildEventPayloadJson(action, summary, snapshot);
        _eventBus.Publish(new DemoSseEvent(
            Type: "event",
            TimestampUtc: snapshot.SimulatedNowUtc,
            SessionId: null,
            RunId: null,
            Provider: provider,
            Text: summary,
            Session: null,
            Factory: null,
            EventKind: "AccountPoolEvent",
            PayloadJson: payloadJson));
    }

    private static string BuildEventPayloadJson(string action, string summary, AccountPoolDashboardDto snapshot)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("action", action);
            writer.WriteString("summary", summary);
            writer.WriteString("simulatedNowUtc", snapshot.SimulatedNowUtc);
            writer.WriteNumber("selectionCount", snapshot.SelectionCount);
            writer.WriteNumber("failoverCount", snapshot.FailoverCount);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string FormatPreOutputSummary(IReadOnlyList<HarnessStartSpec> specs, TurnResult result)
    {
        string first = specs.Count > 0 ? specs[0].AccountId?.Value ?? "none" : "none";
        string second = specs.Count > 1 ? specs[1].AccountId?.Value ?? "none" : "none";
        return specs.Count >= 2
            ? $"Pre-output 429 on '{first}' cooled down & failed over transparently to '{second}': Outcome={result.Outcome}."
            : $"Pre-output 429 on '{first}' ended with Outcome={result.Outcome} (attempts: {specs.Count}).";
    }

    private static AccountAuthMaterial BuildSyntheticMaterial(
        AgentProviderId provider,
        AccountId accountId,
        AccountAuthKind kind,
        bool preferFd,
        string? authCommand,
        DateTimeOffset expiresAtUtc)
    {
        string syntheticValue = string.Concat(
            "demo",
            "-",
            "synthetic",
            "-",
            provider.Value,
            "-",
            accountId.Value,
            "-",
            Guid.NewGuid().ToString("N"));

        return new AccountAuthMaterial
        {
            Provider = provider,
            AccountId = accountId,
            Kind = kind,
            SecretBytes = Encoding.UTF8.GetBytes(syntheticValue),
            ProfileDirectory = kind == AccountAuthKind.ManagedProfileDirectory
                ? string.Concat("/tmp/agentsdk-demo-profiles/", provider.Value, "/", accountId.Value)
                : null,
            AuthCommand = authCommand,
            PreferFileDescriptor = preferFd,
            ExpiresAtUtc = expiresAtUtc,
        };
    }

    private static QuotaObservedEvent CreateQuotaEvent(
        SessionId sessionId,
        AgentProviderId provider,
        AccountId accountId,
        string status,
        string window,
        double utilization,
        DateTimeOffset resetsAtUtc,
        string eventId) => new()
        {
            SessionId = sessionId,
            JournalEpoch = "j1",
            EventId = eventId,
            Provider = provider,
            AccountId = accountId,
            Status = status,
            LimitingWindow = window,
            Utilization = utilization,
            ResetsAtUtc = resetsAtUtc,
        };

    private static AgentEvent[] BuildSuccessTurnEvents(
        SessionId sessionId,
        ulong lineNo,
        DateTimeOffset ts,
        string text) =>
    [
        new TurnEvent { SessionId = sessionId, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = false, EventId = $"ts-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
        new TranscriptItemEvent { SessionId = sessionId, JournalEpoch = "j1", ItemId = $"i-{lineNo}", Kind = "assistant_text", IsCompleted = true, Text = text, EventId = $"ti-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
        new TurnEvent { SessionId = sessionId, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = true, Outcome = TurnOutcome.Success, EventId = $"te-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
    ];

    private static double ComputeEffectivePercent(double? utilization, DateTimeOffset? resetsAtUtc, DateTimeOffset nowUtc)
    {
        if (resetsAtUtc is DateTimeOffset reset && nowUtc >= reset)
        {
            return 0.0;
        }

        return Math.Round((utilization ?? 0.0) * 100.0, 1);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), string.Concat("agentsdk-demo-acct-", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record SeedAccount(
        AgentProviderId Provider,
        AccountId AccountId,
        string AuthModeLabel,
        AccountAuthKind AuthKind,
        bool PreferFd,
        string? AuthCommand,
        double FiveHourUtilization,
        double SevenDayUtilization);

    private sealed record ActionOutcome(
        string? Provider,
        string Summary,
        AccountPoolDashboardDto Snapshot);

    private sealed class ManualClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private readonly Lock _clockGate = new();
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_clockGate)
            {
                return _utcNow;
            }
        }

        public void Advance(TimeSpan delta)
        {
            lock (_clockGate)
            {
                _utcNow = _utcNow.Add(delta);
            }
        }

        public void Reset(DateTimeOffset utcNow)
        {
            lock (_clockGate)
            {
                _utcNow = utcNow;
            }
        }
    }
}
