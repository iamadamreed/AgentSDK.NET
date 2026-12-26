using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Hosting.Processes.Resilience;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Session.Accounts;

namespace AgentSdk.AotSmoke;

internal static class ProcessAndAccountSmokeScenarios
{
    public static async Task VerifyM5ResilienceAndSecurityAsync()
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

    public static async Task VerifyM55MultiAccountAsync(DateTimeOffset timestamp)
    {
        AccountId accountA = new("acct-a");
        AccountId accountB = new("acct-b");

        InMemoryAccountCredentialStore store = new();
        store.Set(new AccountAuthMaterial
        {
            Provider = AgentProviderId.Claude,
            AccountId = accountA,
            Kind = AccountAuthKind.StaticOAuthToken,
            SecretBytes = "initial-secret"u8.ToArray(),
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
                    SecretBytes = "refreshed-secret"u8.ToArray(),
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

    private static void VerifyM55AccountJsonRoundTrip(AccountPoolEntry entry, AccountId accountId, DateTimeOffset timestamp)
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

    public static async Task VerifyM6HolderAndSandboxAsync(DateTimeOffset timestamp)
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
                await journal.AppendAsync(HolderFrameKind.Stdout, lineNumber: 1, timestamp, "{\"ok\":true}"u8.ToArray()).ConfigureAwait(false);
                await journal.AppendAsync(HolderFrameKind.Exit, lineNumber: 0, timestamp.AddSeconds(1), exitPayload).ConfigureAwait(false);
            }

            // Simulate a torn trailing write by appending 2 garbage bytes.
            FileStream fs = new(journalPath, FileMode.Append, FileAccess.Write, FileShare.None);
            await using (fs.ConfigureAwait(false))
            {
                await fs.WriteAsync(new byte[] { 0xDE, 0xAD }).ConfigureAwait(false);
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

    private static void VerifyM6IdentityAndSandboxBuilders(string workspaceDir)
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

    private static void VerifyM6JsonRoundTrip(DateTimeOffset timestamp)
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
}
