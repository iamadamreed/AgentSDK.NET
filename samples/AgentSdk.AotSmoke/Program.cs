// AgentSdk.AotSmoke — NativeAOT smoke executable exercising AOT-sensitive Ring 0-1 APIs
// with zero reflection and source-generated JSON serialization.

using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Hosting.Processes.Resilience;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Mcp;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Mcp;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Security;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Services;
using AgentSdk.Nats.Telemetry;
using AgentSdk.Serialization.Protobuf;
using AgentSdk.Serialization.Protobuf.Effects;
using AgentSdk.Session;
using AgentSdk.Session.Accounts;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using AgentSdk.Statechart;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;

DateTimeOffset baseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
SessionId sessionId = new("aot-smoke-session");

VerifyJsonRoundTrip(sessionId, baseTime);
VerifySessionFold(sessionId, baseTime);
VerifyToolPolicyCompiler();
VerifyStatechart();
await VerifyDiffRatchetStageGateAsync().ConfigureAwait(false);
await VerifyM5ResilienceAndSecurityAsync().ConfigureAwait(false);
await VerifyM55MultiAccountAsync(baseTime).ConfigureAwait(false);
await VerifyM6HolderAndSandboxAsync(baseTime).ConfigureAwait(false);
VerifyM7NatsAotSmoke(baseTime);
await VerifyM8OssAdoptionsAsync().ConfigureAwait(false);
VerifyM9ProtobufAotSmoke(baseTime);
await VerifyM11NatsMcpAndMicroAotSmokeAsync().ConfigureAwait(false);
VerifyM12AotSmoke(baseTime);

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

static async Task VerifyM6HolderAndSandboxAsync(DateTimeOffset timestamp)
{
    string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-aot-m6-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        string journalPath = Path.Combine(tempDir, "holder.journal");
        ProcessExitInfo exitInfo = new(ExitCode: 0, ProcessExitReason.Normal, StderrTail: string.Empty)
        {
            ExitedAtUtc = timestamp.AddSeconds(1),
        };
        byte[] exitPayload = JsonSerializer.SerializeToUtf8Bytes(exitInfo, AgentSdkJsonContext.Default.ProcessExitInfo);

        using (HolderFrameJournal journal = HolderFrameJournal.OpenOrRecover(journalPath))
        {
            await journal.AppendAsync(HolderFrameKind.Stdout, lineNumber: 1, timestamp, Encoding.UTF8.GetBytes("{\"ok\":true}")).ConfigureAwait(false);
            await journal.AppendAsync(HolderFrameKind.Exit, lineNumber: 0, timestamp.AddSeconds(1), exitPayload).ConfigureAwait(false);
        }

        // Simulate a torn trailing write by appending 2 garbage bytes.
        using (FileStream fs = new(journalPath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            byte[] torn = [0xDE, 0xAD];
            await fs.WriteAsync(torn).ConfigureAwait(false);
        }

        using (HolderFrameJournal recovered = HolderFrameJournal.OpenOrRecover(journalPath))
        {
            if (recovered.LastStdoutLine != 1 || recovered.ExitInfo is null || recovered.ExitInfo.Reason != ProcessExitReason.Normal)
            {
                throw new InvalidOperationException("HolderFrameJournal recovery did not preserve LastStdoutLine and ExitInfo.");
            }
        }

        VerifyM6IdentityAndSandboxBuilders(tempDir);
        VerifyM6JsonRoundTrip(timestamp);
    }
    finally
    {
        if (Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

static void VerifyM6IdentityAndSandboxBuilders(string workspaceDir)
{
    ProcessIdentity? selfIdentity = ProcessIdentityInspector.TryInspect(Environment.ProcessId);
    if (selfIdentity is not { } id || id.ProcessId != Environment.ProcessId)
    {
        throw new InvalidOperationException("ProcessIdentityInspector.TryInspect did not return current process identity.");
    }

    SandboxPolicy policy = new();
    byte[] bpf = LinuxSeccompBpfBuilder.Build(policy);
    if (bpf.Length == 0 || bpf.Length % 8 != 0)
    {
        throw new InvalidOperationException($"LinuxSeccompBpfBuilder.Build returned invalid BPF length: {bpf.Length}.");
    }

    AgentLaunchPlan plan = new()
    {
        ExecutablePath = "/bin/true",
        Arguments = [],
        WorkingDirectory = workspaceDir,
        Environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = workspaceDir,
            ["TMPDIR"] = workspaceDir,
        },
    };

    IReadOnlyList<string> bwrapArgs = LinuxBwrapSandboxBuilder.BuildArguments(plan, policy);
    if (!bwrapArgs.Contains("--unshare-all", StringComparer.Ordinal)
        || !bwrapArgs.Contains("--ro-bind", StringComparer.Ordinal))
    {
        throw new InvalidOperationException("LinuxBwrapSandboxBuilder.BuildArguments missing expected isolation flags.");
    }

    string seatbeltProfile = MacOsSeatbeltProfileBuilder.BuildProfile(plan, policy);
    if (!seatbeltProfile.Contains("(deny default)", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("MacOsSeatbeltProfileBuilder.BuildProfile missing '(deny default)'.");
    }
}

static void VerifyM6JsonRoundTrip(DateTimeOffset timestamp)
{
    SessionId sessionId = new("aot-m6-session");
    ProcessIdentity identity = new(ProcessId: 4242, StartTimeUtcTicks: timestamp.UtcTicks, HolderProcessId: 4200);

    ProcessReattachRequest reattach = new(sessionId, AgentEpoch: 3, AfterLine: 17, ExpectedIdentity: identity);
    string reattachJson = JsonSerializer.Serialize(reattach, AgentSdkJsonContext.Default.ProcessReattachRequest);
    ProcessReattachRequest? rtReattach = JsonSerializer.Deserialize(reattachJson, AgentSdkJsonContext.Default.ProcessReattachRequest);
    if (rtReattach is null || rtReattach.AgentEpoch != 3 || rtReattach.AfterLine != 17 || rtReattach.ExpectedIdentity != identity)
    {
        throw new InvalidOperationException("ProcessReattachRequest JSON round-trip failed.");
    }

    OrphanProcessInfo orphan = new(sessionId, AgentEpoch: 3, identity, timestamp.AddMinutes(5), IsAlive: true, StateDirectory: "/tmp/m6");
    string orphanJson = JsonSerializer.Serialize(orphan, AgentSdkJsonContext.Default.OrphanProcessInfo);
    OrphanProcessInfo? rtOrphan = JsonSerializer.Deserialize(orphanJson, AgentSdkJsonContext.Default.OrphanProcessInfo);
    if (rtOrphan is null || !rtOrphan.IsAlive || rtOrphan.Identity != identity)
    {
        throw new InvalidOperationException("OrphanProcessInfo JSON round-trip failed.");
    }

    SandboxPreflightResult preflight = new(IsAvailable: true, Backend: "bwrap", FailureReason: null, AppArmorRestrictedUserNs: false);
    string preflightJson = JsonSerializer.Serialize(preflight, AgentSdkJsonContext.Default.SandboxPreflightResult);
    SandboxPreflightResult? rtPreflight = JsonSerializer.Deserialize(preflightJson, AgentSdkJsonContext.Default.SandboxPreflightResult);
    if (rtPreflight is null || !rtPreflight.IsAvailable || !string.Equals(rtPreflight.Backend, "bwrap", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("SandboxPreflightResult JSON round-trip failed.");
    }
}

static void VerifyM7NatsAotSmoke(DateTimeOffset timestamp)
{
    string poolSubject = VerifyM7FabricSpecsAndSubjects();
    VerifyM7TracePropagation();
    VerifyM7JsonRoundTrips(poolSubject, timestamp);
}

static string VerifyM7FabricSpecsAndSubjects()
{
    SubjectRegistry subjects = new("aot-pref");
    StreamSpec streamSpec = new()
    {
        Name = subjects.WorkQueueStream,
        Subjects = [subjects.WorkQueueAllWildcard()],
        Storage = StreamStorage.Memory,
        Retention = StreamRetention.WorkQueue,
        Discard = StreamDiscard.New,
        MaxAge = FabricLimits.UnlimitedDuration,
        MaxBytes = 16 * 1024 * 1024,
        MaxMsgs = FabricLimits.Unlimited,
        MaxMsgSize = 1024 * 1024,
        DuplicatesWindow = TimeSpan.FromMinutes(2),
        Replicas = 1,
    };
    streamSpec.Validate();

    string poolSubject = subjects.WorkQueuePoolSubject("prod", "linux", "claude", WorkPriorityLane.P0Interactive);
    if (!poolSubject.StartsWith("aot-pref.fx.pool.", StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"SubjectRegistry produced unexpected subject: {poolSubject}");
    }

    return poolSubject;
}

static void VerifyM7TracePropagation()
{
    using ActivityListener listener = new()
    {
        ShouldListenTo = static source => string.Equals(source.Name, "AgentSdk", StringComparison.Ordinal),
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };
    ActivitySource.AddActivityListener(listener);
    using Activity parent = new("aot-parent");
    parent.SetIdFormat(ActivityIdFormat.W3C);
    parent.TraceStateString = "vendor=agentsdk";
    parent.AddBaggage("tenant", "aot-smoke");
    parent.Start();

    NatsHeaders headers = new();
    NatsTracePropagator.Inject(parent, headers);
    IReadOnlyDictionary<string, string> extractedBaggage = NatsTracePropagator.ExtractBaggage(headers);
    if (!extractedBaggage.TryGetValue("tenant", out string? tenant)
        || !string.Equals(tenant, "aot-smoke", StringComparison.Ordinal)
        || !headers.TryGetLastValue(NatsTracePropagator.TraceParentHeader, out string? tp)
        || string.IsNullOrWhiteSpace(tp))
    {
        throw new InvalidOperationException("NatsTracePropagator failed to inject/extract W3C trace context or baggage.");
    }

    parent.Stop();
}

static void VerifyM7JsonRoundTrips(string poolSubject, DateTimeOffset timestamp)
{
    WorkItem item = new()
    {
        Id = "aot-item-1",
        IdempotencyKey = "aot-idem-1",
        RootRunId = new RunId("aot-run-1"),
        Lane = WorkPriorityLane.P1InFlightAndWarmForks,
        PayloadType = "turn",
        PayloadJson = "{\"hello\":\"aot\"}",
        RequiredProvider = AgentProviderId.Claude,
    };
    NatsWorkItemEnvelope envelope = new(item, poolSubject, IsHostAffinity: false, OriginalPreferredWorkerId: null, timestamp);
    byte[] envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, NatsJsonContext.Default.NatsWorkItemEnvelope);
    NatsWorkItemEnvelope? rtEnvelope = JsonSerializer.Deserialize(envelopeBytes, NatsJsonContext.Default.NatsWorkItemEnvelope);
    if (rtEnvelope is null || !string.Equals(rtEnvelope.Item.Id, item.Id, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("NatsWorkItemEnvelope JSON round-trip failed.");
    }

    NatsSessionCreateRequest createReq = new()
    {
        SessionId = "aot-sess-1",
        AgentSlug = "dotnet-expert",
        PreferredProvider = "claude",
        ClientId = "cli-1",
    };
    string reqJson = JsonSerializer.Serialize(createReq, NatsJsonContext.Default.NatsSessionCreateRequest);
    NatsSessionCreateRequest? rtReq = JsonSerializer.Deserialize(reqJson, NatsJsonContext.Default.NatsSessionCreateRequest);
    if (rtReq is null || !string.Equals(rtReq.SessionId, "aot-sess-1", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("NatsSessionCreateRequest JSON round-trip failed.");
    }

    NatsQuotaRecord quota = new("claude", "acct-1", timestamp.AddMinutes(5), timestamp);
    string quotaJson = JsonSerializer.Serialize(quota, NatsJsonContext.Default.NatsQuotaRecord);
    NatsQuotaRecord? rtQuota = JsonSerializer.Deserialize(quotaJson, NatsJsonContext.Default.NatsQuotaRecord);
    if (rtQuota is null || !string.Equals(rtQuota.AccountId, "acct-1", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("NatsQuotaRecord JSON round-trip failed.");
    }

    NatsWorkerHeartbeatRecord hb = new(
        new WorkerCapabilityAdvertisement
        {
            WorkerId = new WorkerId("w-aot"),
            SupportedProviders = [AgentProviderId.Claude],
            HeartbeatExpiresAtUtc = timestamp.AddSeconds(30),
        },
        timestamp,
        Os: "linux",
        Profile: "prod");
    string hbJson = JsonSerializer.Serialize(hb, NatsJsonContext.Default.NatsWorkerHeartbeatRecord);
    NatsWorkerHeartbeatRecord? rtHb = JsonSerializer.Deserialize(hbJson, NatsJsonContext.Default.NatsWorkerHeartbeatRecord);
    if (rtHb is null || !string.Equals(rtHb.Advertisement.WorkerId.Value, "w-aot", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("NatsWorkerHeartbeatRecord JSON round-trip failed.");
    }
}

static async Task VerifyM8OssAdoptionsAsync()
{
    await VerifyM8ArtifactSchemaAsync().ConfigureAwait(false);
    VerifyM8CapabilitiesOss();
    await VerifyM8SseParserAsync().ConfigureAwait(false);
}

static async Task VerifyM8ArtifactSchemaAsync()
{
    const string schema = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "$defs": { "tag": { "type": "string", "pattern": "^[a-z]+$" } },
          "type": "object",
          "additionalProperties": false,
          "required": ["name"],
          "properties": { "name": { "$ref": "#/$defs/tag" } }
        }
        """;

    InMemoryArtifactStore store = new();
    await store.WriteAsync("aot-m8", "ok.json", "application/json", """{"name":"valid"}""").ConfigureAwait(false);
    await store.WriteAsync("aot-m8", "bad.json", "application/json", """{"name":"BAD","extra":1}""").ConfigureAwait(false);

    ArtifactSchemaStageGate okGate = new("ok", [new ArtifactSchemaRule { ArtifactName = "ok.json", JsonSchema = schema }]);
    GateVerdict okVerdict = await okGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "w", ArtifactStore = store, ArtifactScope = "aot-m8" }).ConfigureAwait(false);
    if (okVerdict.Status != GateStatus.Passed)
    {
        throw new InvalidOperationException($"Corvus Draft 2020-12 valid payload failed: {okVerdict.Summary}");
    }

    ArtifactSchemaStageGate badGate = new("bad", [new ArtifactSchemaRule { ArtifactName = "bad.json", JsonSchema = schema }]);
    GateVerdict badVerdict = await badGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "w", ArtifactStore = store, ArtifactScope = "aot-m8" }).ConfigureAwait(false);
    if (badVerdict.Status == GateStatus.Passed)
    {
        throw new InvalidOperationException("Corvus Draft 2020-12 invalid payload unexpectedly passed.");
    }
}

static void VerifyM8CapabilitiesOss()
{
    const string md = """
        ---
        name: aot-agent
        description: "AOT YAML check"
        skills: "alpha,beta"
        ---
        System body.
        """;
    AgentPackage pkg = ClaudeMarkdownImporter.ImportAgentMarkdown(md, "aot-agent");
    if (pkg.Skills.Count != 1 || !string.Equals(pkg.Skills[0], "alpha,beta", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("VYaml quoted-comma preservation failed.");
    }

    if (!SemVerRangeMatcher.IsMatch("10.0.100", "^10.0.0 || ^11.0.0") || SemVerRangeMatcher.IsMatch("9.0.0", "^10.0.0 || ^11.0.0"))
    {
        throw new InvalidOperationException("Semver v3 range check failed.");
    }

    if (!PathGlobMatcher.IsMatch(".git/config", ".git/**") || PathGlobMatcher.IsMatch("src/app.cs", ".git/**"))
    {
        throw new InvalidOperationException("PathGlobMatcher FileSystemGlobbing check failed.");
    }
}

static async Task VerifyM8SseParserAsync()
{
    const string sse = ": keepalive\nevent: endpoint\ndata: /messages\n\ndata: {\"ok\":true}\n\n";
    using MemoryStream stream = new(Encoding.UTF8.GetBytes(sse));
    List<SseItem<string>> items = [];
    await foreach (SseItem<string> item in SseParser.Create(stream).EnumerateAsync().ConfigureAwait(false))
    {
        items.Add(item);
    }

    if (items.Count != 2 || !string.Equals(items[0].EventType, "endpoint", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("BCL SseParser round-trip failed.");
    }
}

static void VerifyM9ProtobufAotSmoke(DateTimeOffset timestamp)
{
    VerifyM9TurnEvent(timestamp);
    VerifyM9UsageEvent(timestamp);
    VerifyM9ProtobufSnapshot(timestamp);
    VerifyM9EffectEnvelope(timestamp);
    VerifyM9EffectResult(timestamp);
}

static void VerifyM9TurnEvent(DateTimeOffset timestamp)
{
    ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
    AgentEvent turnEvent = new TurnEvent
    {
        SessionId = new SessionId("aot-m9-session"),
        Sequence = 1,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        SourceTimestampUtc = timestamp,
        PublishedAtUtc = timestamp,
        EventId = "evt-m9-turn",
        TurnId = "turn-m9-1",
        IsCompleted = true,
        Outcome = TurnOutcome.Success,
        StopReason = "end_turn",
        DurationMs = 95,
    };

    ReadOnlyMemory<byte> turnBytes = serializer.Serialize(turnEvent);
    AgentEvent rtTurnBase = serializer.Deserialize<AgentEvent>(turnBytes.Span);
    if (rtTurnBase is not TurnEvent rtTurn
        || !string.Equals(rtTurn.TurnId, "turn-m9-1", StringComparison.Ordinal)
        || rtTurn.Outcome != TurnOutcome.Success
        || rtTurn.Sequence != 1)
    {
        throw new InvalidOperationException("Protobuf polymorphic TurnEvent round-trip failed.");
    }
}

static void VerifyM9UsageEvent(DateTimeOffset timestamp)
{
    ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
    AgentEvent usageEvent = new UsageObservedEvent
    {
        SessionId = new SessionId("aot-m9-session"),
        Sequence = 2,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        SourceTimestampUtc = timestamp.AddSeconds(1),
        PublishedAtUtc = timestamp.AddSeconds(1),
        EventId = "evt-m9-usage",
        TurnId = "turn-m9-1",
        Model = "claude-sonnet-4",
        InputTokens = 1200,
        OutputTokens = 300,
        CacheReadTokens = 800,
        EstimatedCostUsd = 0.01234m,
        IsTurnTotal = true,
    };

    ReadOnlyMemory<byte> usageBytes = serializer.Serialize(usageEvent);
    AgentEvent rtUsageBase = serializer.Deserialize<AgentEvent>(usageBytes.Span);
    if (rtUsageBase is not UsageObservedEvent rtUsage
        || rtUsage.EstimatedCostUsd != 0.01234m
        || !string.Equals(rtUsage.Model, "claude-sonnet-4", StringComparison.Ordinal)
        || rtUsage.CacheReadTokens != 800)
    {
        throw new InvalidOperationException("Protobuf polymorphic UsageObservedEvent round-trip failed.");
    }
}

static void VerifyM9ProtobufSnapshot(DateTimeOffset timestamp)
{
    ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
    SessionId sessionId = new("aot-m9-session");
    ProcessIdentity activeProcess = new(ProcessId: 9001, StartTimeUtcTicks: timestamp.UtcTicks, HolderProcessId: 9000);
    PendingInteraction interaction = new(
        "int-m9-1",
        "approval",
        "Approve deployment?",
        "{\"env\":\"staging\"}",
        [new InteractionOption("opt-yes", "Approve", "Proceed with rollout")],
        timestamp);

    SessionSnapshot snapshot = new()
    {
        SessionId = sessionId,
        Provider = AgentProviderId.Claude,
        RunId = new RunId("run-m9"),
        AccountId = new AccountId("acct-m9"),
        State = SessionState.WarmIdle,
        LastSequence = 5,
        CompletedTurns = 2,
        TotalSpentUsd = 0.01234m,
        PendingInteractions = new Dictionary<string, PendingInteraction>(StringComparer.Ordinal)
        {
            [interaction.InteractionId] = interaction,
        },
        AdmittedSendKeys = new HashSet<string>(StringComparer.Ordinal) { "send-key-m9-1" },
        ActiveProcess = activeProcess,
        UpdatedAtUtc = timestamp,
    };

    ReadOnlyMemory<byte> bytes = serializer.Serialize(snapshot);
    SessionSnapshot rt = serializer.Deserialize<SessionSnapshot>(bytes.Span);
    if (!string.Equals(rt.SessionId.Value, sessionId.Value, StringComparison.Ordinal)
        || rt.ActiveProcess != activeProcess
        || rt.TotalSpentUsd != 0.01234m
        || !rt.AdmittedSendKeys.Contains("send-key-m9-1")
        || !rt.PendingInteractions.TryGetValue("int-m9-1", out PendingInteraction? rtInteraction)
        || rtInteraction.Options.Count != 1
        || !string.Equals(rtInteraction.Options[0].Id, "opt-yes", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("Protobuf SessionSnapshot round-trip failed.");
    }
}

static void VerifyM9EffectEnvelope(DateTimeOffset timestamp)
{
    ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
    EffectWireEnvelope envelope = new()
    {
        EffectId = "fx-m9-1",
        IdempotencyKey = "idem-m9-1",
        RootRunId = new RunId("run-m9"),
        PriorityLane = 1,
        RoutingMode = 2,
        PreferredWorkerId = new WorkerId("w-m9"),
        PreferredAccountId = new AccountId("acct-m9"),
        RequiredProvider = AgentProviderId.Claude,
        FallbackProviders = [AgentProviderId.Grok],
        PlacementTags = ["linux"],
        RequiredHostCapabilities = ["sandbox"],
        CacheWarmUntilUtc = timestamp.AddMinutes(5),
        Kind = EffectWireKind.SpawnAgent,
        SpawnAgent = new SpawnAgentWireEffect("dotnet-expert", "implement", "Fix issue"),
    };

    ReadOnlyMemory<byte> envBytes = serializer.Serialize(envelope);
    EffectWireEnvelope rtEnv = serializer.Deserialize<EffectWireEnvelope>(envBytes.Span);
    if (rtEnv.Kind != EffectWireKind.SpawnAgent
        || rtEnv.SpawnAgent is null
        || !string.Equals(rtEnv.SpawnAgent.AgentSlug, "dotnet-expert", StringComparison.Ordinal)
        || !string.Equals(rtEnv.SpawnAgent.PromptTemplate, "Fix issue", StringComparison.Ordinal)
        || !string.Equals(rtEnv.EffectId, "fx-m9-1", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("Protobuf EffectWireEnvelope round-trip failed.");
    }
}

static void VerifyM9EffectResult(DateTimeOffset timestamp)
{
    ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
    EffectWireResult result = new()
    {
        EffectId = "fx-m9-1",
        IdempotencyKey = "idem-m9-1",
        Succeeded = false,
        ErrorMessage = "Gate rejected change.",
        CompletedAtUtc = timestamp,
        Findings = [new GateFindingWireItem("diff-ratchet", "error", "Protected path modified", "Directory.Build.props", 12)],
    };

    ReadOnlyMemory<byte> resBytes = serializer.Serialize(result);
    EffectWireResult rtRes = serializer.Deserialize<EffectWireResult>(resBytes.Span);
    if (rtRes.Succeeded
        || !string.Equals(rtRes.ErrorMessage, "Gate rejected change.", StringComparison.Ordinal)
        || rtRes.Findings.Count != 1
        || !string.Equals(rtRes.Findings[0].Check, "diff-ratchet", StringComparison.Ordinal)
        || !string.Equals(rtRes.Findings[0].Path, "Directory.Build.props", StringComparison.Ordinal)
        || rtRes.Findings[0].Line != 12)
    {
        throw new InvalidOperationException("Protobuf EffectWireResult round-trip failed.");
    }
}

static async Task VerifyM11NatsMcpAndMicroAotSmokeAsync()
{
    AgentSdk.AotSmoke.AotServiceCollection services = [];
    services.AddAgentNats(opts =>
    {
        opts.SubjectPrefix = "aot-m11";
        opts.Storage = StreamStorage.Memory;
    });

    if (!services.Any(sd => sd.ServiceType == typeof(INatsSerializerRegistry)))
    {
        throw new InvalidOperationException("AddAgentNats did not register INatsSerializerRegistry.");
    }

    SubjectRegistry subjects = new("aot-m11");
    string mcpSubject = subjects.McpRequestSubject("gw-1", "echo");
    if (!string.Equals(mcpSubject, "aot-m11.mcp.gw-1.echo.req", StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"Unexpected MCP request subject: {mcpSubject}");
    }

    NatsHeaders headers = new();
    McpGatewayFilter filter = new()
    {
        AllowTools = new HashSet<string>(StringComparer.Ordinal) { "read_file" },
        DenyTools = new HashSet<string>(StringComparer.Ordinal) { "delete_all" },
    };
    NatsMcpStreamChunkHeaders.ApplyFilterHeaders(headers, filter);
    McpGatewayFilter? decodedFilter = NatsMcpStreamChunkHeaders.ReadFilterHeaders(headers);
    if (decodedFilter is null || !decodedFilter.IsAllowed("read_file") || decodedFilter.IsAllowed("delete_all"))
    {
        throw new InvalidOperationException("NatsMcpStreamChunkHeaders filter round-trip failed.");
    }

    WorkerMicroStats stats = new()
    {
        ActiveSlots = 2,
        OwnedSessions = 3,
        Draining = false,
        OpenCircuits = 0,
        Os = "linux",
        Providers = ["claude"],
        Toolchains = ["dotnet-10"],
    };
    WorkerMicroStats roundTrippedStats = WorkerMicroStats.FromJsonNode(stats.ToJsonObject());
    if (roundTrippedStats.ActiveSlots != 2 || !string.Equals(roundTrippedStats.Os, "linux", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("WorkerMicroStats JsonNode round-trip failed.");
    }

    await VerifyM11NatsWireConstructionAsync(subjects, stats).ConfigureAwait(false);
}

static async Task VerifyM11NatsWireConstructionAsync(SubjectRegistry subjects, WorkerMicroStats stats)
{
    NatsOpts natsOpts = NatsOpts.Default with
    {
        Url = "nats://127.0.0.1:4222",
        SerializerRegistry = new NatsJsonContextSerializerRegistry(NatsJsonContext.Default, AgentSdkJsonContext.Default),
    };
    NatsConnection connection = new(natsOpts);
    await using (connection.ConfigureAwait(false))
    {
        NatsMcpGatewayTunnel tunnel = new(connection, subjects, "gw-1");
        using HttpClient httpClient = new(McpGateway.CreateSafeHttpHandler(), disposeHandler: true);
        _ = new McpGateway(httpClient, credentialResolver: null, new McpGatewayOptions(), tunnel);

        NatsMcpTunnelResponder responder = new(
            connection,
            subjects,
            "gw-1",
            new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal));
        await using (responder.ConfigureAwait(false))
        {
            NatsWorkerMicroService micro = new(connection, new WorkerId("w-aot"), "1.0.0", () => stats);
            await using (micro.ConfigureAwait(false))
            {
                if (!string.Equals(micro.EndpointSubject, "agentsdk.worker.w-aot", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Unexpected micro endpoint subject: {micro.EndpointSubject}");
                }
            }
        }
    }
}

static void VerifyM12AotSmoke(DateTimeOffset timestamp)
{
    byte[] payload = Encoding.UTF8.GetBytes("{\"approve\":true}");
    UndoWindowRecord undo = new()
    {
        ScheduleId = "undo-aot-1",
        TargetSubject = "aot.ev.undo",
        PayloadSha256 = UndoWindowRecord.ComputeSha256Hex(payload),
        ReleaseAtUtc = timestamp.AddMinutes(5),
    };
    string undoJson = JsonSerializer.Serialize(undo, NatsJsonContext.Default.UndoWindowRecord);
    UndoWindowRecord? rtUndo = JsonSerializer.Deserialize(undoJson, NatsJsonContext.Default.UndoWindowRecord);
    if (rtUndo is null || !rtUndo.VerifyExactBytes(payload))
    {
        throw new InvalidOperationException("UndoWindowRecord AOT round-trip or SHA-256 verification failed.");
    }

    TopologyHealthReport report = TopologyHealthReport.Healthy("AOT_CAP_VERSIONS", checkedSources: 1, maxObservedLag: 0);
    string reportJson = JsonSerializer.Serialize(report, NatsJsonContext.Default.TopologyHealthReport);
    TopologyHealthReport? rtReport = JsonSerializer.Deserialize(reportJson, NatsJsonContext.Default.TopologyHealthReport);
    if (rtReport is null || !rtReport.IsHealthy)
    {
        throw new InvalidOperationException("TopologyHealthReport AOT round-trip failed.");
    }

    AuthCalloutRequestClaims req = new()
    {
        JwtId = "jti-aot",
        AuthorizationRequest = new AuthCalloutRequestClaims.AuthCalloutRequestBody
        {
            Type = "authorization_request",
            Version = 2,
            ConnectOptions = new AuthCalloutConnectOptions { Username = "worker-aot", Lang = "dotnet" },
        },
    };
    string reqJson = JsonSerializer.Serialize(req, NatsJsonContext.Default.AuthCalloutRequestClaims);
    AuthCalloutRequestClaims? rtReq = JsonSerializer.Deserialize(reqJson, NatsJsonContext.Default.AuthCalloutRequestClaims);
    if (rtReq?.AuthorizationRequest?.ConnectOptions?.Username is not "worker-aot")
    {
        throw new InvalidOperationException("AuthCalloutRequestClaims AOT round-trip failed.");
    }

    AuthCalloutUserClaims user = new()
    {
        JwtId = "user-aot",
        User = new AuthCalloutUserClaims.AuthCalloutUserBody
        {
            Type = "user",
            Version = 2,
            Pub = new AuthCalloutUserClaims.AuthCalloutPermissionRules { Allow = ["aot.ev.>"] },
        },
    };
    string userJson = JsonSerializer.Serialize(user, NatsJsonContext.Default.AuthCalloutUserClaims);
    AuthCalloutUserClaims? rtUser = JsonSerializer.Deserialize(userJson, NatsJsonContext.Default.AuthCalloutUserClaims);
    if (rtUser?.User?.Pub?.Allow is null || rtUser.User.Pub.Allow.Count != 1)
    {
        throw new InvalidOperationException("AuthCalloutUserClaims AOT round-trip failed.");
    }
}
