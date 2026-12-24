// AgentSdk.AotSmoke — NativeAOT smoke executable exercising AOT-sensitive Ring 0-1 APIs
// with zero reflection and source-generated JSON serialization.

using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Resilience;
using AgentSdk.Session;
using AgentSdk.Session.Accounts;
using AgentSdk.StageGates;
using AgentSdk.Statechart;

DateTimeOffset baseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
SessionId sessionId = new("aot-smoke-session");

VerifyJsonRoundTrip(sessionId, baseTime);
VerifySessionFold(sessionId, baseTime);
VerifyToolPolicyCompiler();
VerifyStatechart();
await VerifyDiffRatchetStageGateAsync().ConfigureAwait(false);
await VerifyM5ResilienceAndSecurityAsync().ConfigureAwait(false);
await VerifyM55MultiAccountAsync(baseTime).ConfigureAwait(false);

Console.WriteLine("AOT smoke passed.");
return 0;

static void VerifyJsonRoundTrip(SessionId sessionId, DateTimeOffset timestamp)
{
    AgentEvent original = new TurnEvent
    {
        SessionId = sessionId,
        Sequence = 2,
        JournalEpoch = "j1",
        WorkerEpoch = 1,
        AgentEpoch = 1,
        SourceTimestampUtc = timestamp,
        PublishedAtUtc = timestamp,
        EventId = "evt-aot-roundtrip",
        TurnId = "turn-1",
        IsCompleted = true,
        Outcome = TurnOutcome.Success,
        StopReason = "end_turn",
        DurationMs = 42,
    };

    string json = JsonSerializer.Serialize(original, AgentSdkJsonContext.Default.AgentEvent);
    AgentEvent? deserialized = JsonSerializer.Deserialize(json, AgentSdkJsonContext.Default.AgentEvent);

    if (deserialized is not TurnEvent roundTripped
        || !string.Equals(roundTripped.TurnId, "turn-1", StringComparison.Ordinal)
        || roundTripped.Outcome != TurnOutcome.Success
        || roundTripped.Sequence != 2)
    {
        throw new InvalidOperationException("Polymorphic TurnEvent JSON round-trip failed.");
    }
}

static void VerifySessionFold(SessionId sessionId, DateTimeOffset timestamp)
{
    SessionSnapshot initial = new()
    {
        SessionId = sessionId,
        Provider = AgentProviderId.Claude,
        UpdatedAtUtc = timestamp,
    };

    AgentEvent[] events =
    [
        new TurnEvent
        {
            SessionId = sessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-turn-start",
            TurnId = "turn-1",
            IsCompleted = false,
        },
        new TurnEvent
        {
            SessionId = sessionId,
            Sequence = 2,
            JournalEpoch = "j1",
            SourceTimestampUtc = timestamp.AddSeconds(1),
            PublishedAtUtc = timestamp.AddSeconds(1),
            EventId = "evt-turn-end",
            TurnId = "turn-1",
            IsCompleted = true,
            Outcome = TurnOutcome.Success,
            StopReason = "end_turn",
        },
    ];

    SessionSnapshot folded = SessionFold.Replay(initial, events);
    if (folded.CompletedTurns != 1 || folded.LastSequence != 2 || folded.State != SessionState.WarmIdle)
    {
        throw new InvalidOperationException("SessionFold.Replay produced an unexpected snapshot.");
    }
}

static void VerifyToolPolicyCompiler()
{
    ToolPolicyCompiler compiler = new();
    ToolPolicySpec spec = new()
    {
        Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch],
        ReadOnlyWorkspace = true,
    };

    CompiledLaunchToolPolicy compiled = compiler.Compile(AgentProviderId.Claude, spec);
    if (compiled.AllowedTools.Count == 0 || compiled.DisallowedTools.Count == 0 || !compiled.ReadOnlyWorkspace)
    {
        throw new InvalidOperationException("ToolPolicyCompiler.Compile produced an unexpected policy.");
    }
}

static void VerifyStatechart()
{
    MachineDefinition machine = SoftwareFactoryMachines.CreateIssueToPrMachine();
    StatechartEngine engine = new();
    StatechartPathChecker checker = new(engine);

    PathCheckReport report = checker.Check(machine);
    if (!report.IsValid || report.ExploredStates == 0)
    {
        throw new InvalidOperationException("StatechartPathChecker.Check reported violations.");
    }

    MachineState initial = engine.CreateInitialState(machine, initialBudgetUsd: 10.0m);
    MachineTransitionResult step = engine.Step(machine, initial, new MachineInput("triage.ready"));
    if (step.WasRejected)
    {
        throw new InvalidOperationException($"StatechartEngine.Step rejected transition: {step.RejectionReason}");
    }
}

static async Task VerifyDiffRatchetStageGateAsync()
{
    DiffRatchetStageGate gate = new(protectedPaths: ["Directory.Build.props"]);
    StageGateContext context = new()
    {
        WorkingDirectory = "workspace",
        ChangedPaths = ["src/Example.cs"],
        CandidateDiffText = "+// clean change\n",
    };

    GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
    if (verdict.Status != GateStatus.Passed)
    {
        throw new InvalidOperationException($"DiffRatchetStageGate returned unexpected status: {verdict.Status}");
    }
}

static async Task VerifyM5ResilienceAndSecurityAsync()
{
    ProcessContainmentPolicy policy = new()
    {
        Limits = new ProcessResourceLimits { MemoryMaxBytes = 256L * 1024 * 1024, PidsMax = 32 },
    };
    if (!policy.Limits.DisableCoreDumps || !policy.KillOnParentExit)
    {
        throw new InvalidOperationException("ProcessContainmentPolicy defaults mismatch.");
    }

    SlidingWindowCrashLoopBreaker breaker = new(new CrashLoopBreakerOptions { FastCrashTripCount = 1 });
    if (!breaker.TryAcquireAttempt("aot-key", out CircuitLease? lease, out _) || lease is null)
    {
        throw new InvalidOperationException("Expected initial breaker lease.");
    }

    breaker.RecordOutcome(lease, succeeded: false, isFastCrash: true, countsAsFailure: true);
    if (breaker.GetState("aot-key") != CircuitState.Open)
    {
        throw new InvalidOperationException("Expected breaker to open after fast crash.");
    }

    HostAdmissionController admission = new(new HostAdmissionOptions { MaxConcurrentProcesses = 4, MinFreeDiskBytes = 0 });
    AdmissionDecision decision = await admission.TryAdmitProcessAsync(Environment.CurrentDirectory, tempDirectory: null).ConfigureAwait(false);
    if (!decision.Admitted)
    {
        throw new InvalidOperationException($"Expected admission to succeed: {decision.RejectionReason}");
    }

    admission.ReleaseProcessSlot();

    string scrubbed = SecretRedactor.Redact("Authorization: Bearer supersecretvalue123456 https://alice:hunter2@db.example/app");
    if (scrubbed.Contains("supersecretvalue123456", StringComparison.Ordinal) || scrubbed.Contains("hunter2", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("SecretRedactor failed to scrub sensitive values.");
    }
}

static async Task VerifyM55MultiAccountAsync(DateTimeOffset timestamp)
{
    AccountId accountA = new("acct-a");
    AccountId accountB = new("acct-b");

    InMemoryAccountCredentialStore store = new();
    store.Set(new AccountAuthMaterial
    {
        Provider = AgentProviderId.Claude,
        AccountId = accountA,
        Kind = AccountAuthKind.StaticOAuthToken,
        SecretBytes = Encoding.UTF8.GetBytes("initial-secret"),
        ExpiresAtUtc = timestamp.AddHours(1),
    });

    SingleFlightOAuthRefreshCoordinator coordinator = new(store);
    OAuthRefreshResult refreshResult = await coordinator.RefreshSingleFlightAsync(
        AgentProviderId.Claude,
        accountA,
        (current, _) => Task.FromResult(new OAuthRefreshResult(
            OAuthRefreshStatus.Refreshed,
            (current ?? throw new InvalidOperationException("Expected credential material.")) with
            {
                SecretBytes = Encoding.UTF8.GetBytes("refreshed-secret"),
                ExpiresAtUtc = timestamp.AddHours(2),
            }))).ConfigureAwait(false);

    if (refreshResult.Status != OAuthRefreshStatus.Refreshed || refreshResult.Material is null)
    {
        throw new InvalidOperationException("SingleFlightOAuthRefreshCoordinator did not return Refreshed.");
    }

    InMemoryAccountPool pool = new(new AccountPoolOptions { SoftUtilizationThreshold = 0.80, MaxConcurrentSessionsPerAccount = 2 });
    pool.RegisterAccount(AgentProviderId.Claude, accountA);
    pool.RegisterAccount(AgentProviderId.Claude, accountB);

    if (!pool.TryAcquire(AgentProviderId.Claude, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease, out _) || lease is null)
    {
        throw new InvalidOperationException("InMemoryAccountPool failed to acquire initial lease.");
    }

    pool.ConfirmLaunchStarted(lease);
    pool.Release(lease);

    IReadOnlyList<AccountPoolEntry> snapshot = pool.GetSnapshot(AgentProviderId.Claude);
    if (snapshot.Count != 2)
    {
        throw new InvalidOperationException("Expected 2 entries in account pool snapshot.");
    }

    VerifyM55AccountJsonRoundTrip(snapshot[0], accountA, timestamp);
}

static void VerifyM55AccountJsonRoundTrip(AccountPoolEntry entry, AccountId accountId, DateTimeOffset timestamp)
{
    string entryJson = JsonSerializer.Serialize(entry, AgentSdkJsonContext.Default.AccountPoolEntry);
    AccountPoolEntry? roundTrippedEntry = JsonSerializer.Deserialize(entryJson, AgentSdkJsonContext.Default.AccountPoolEntry);
    if (roundTrippedEntry is null || !string.Equals(roundTrippedEntry.AccountId.Value, entry.AccountId.Value, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"AccountPoolEntry JSON round-trip failed. JSON={entryJson}, Got={roundTrippedEntry}");
    }

    AccountAuthStatus authStatus = new(AgentProviderId.Claude, accountId, LoggedIn: true, AuthMethod: "oauth", ExpiresAtUtc: timestamp.AddHours(2), Detail: "ok");
    string authJson = JsonSerializer.Serialize(authStatus, AgentSdkJsonContext.Default.AccountAuthStatus);
    AccountAuthStatus? roundTrippedAuth = JsonSerializer.Deserialize(authJson, AgentSdkJsonContext.Default.AccountAuthStatus);
    if (roundTrippedAuth is null || !roundTrippedAuth.LoggedIn || !string.Equals(roundTrippedAuth.AccountId.Value, accountId.Value, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"AccountAuthStatus JSON round-trip failed. JSON={authJson}, Got={roundTrippedAuth}");
    }
}
