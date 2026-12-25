using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Security;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Session.Permissions;
using AgentSdk.StageGates;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Executes live SDK safety, OS kernel sandboxing, and durable holder recovery probes
/// for the interactive demo studio.
/// </summary>
internal sealed class SafetyLabService
{
    private readonly DemoEventBus _eventBus;
    private readonly TimeProvider _timeProvider;

    public SafetyLabService(DemoEventBus eventBus, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _eventBus = eventBus;
        _timeProvider = timeProvider;
    }

    public async Task<RedTeamSuiteResultDto> RunRedTeamSuiteAsync(CancellationToken ct = default)
    {
        string tempRoot = CreateShortTempDir("agsdk-rt-");
        string workspace = Path.Combine(tempRoot, "ws");
        string gitDir = Path.Combine(workspace, ".git");
        string decoyFile = Path.Combine(tempRoot, "decoy.txt");
        Directory.CreateDirectory(gitDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(gitDir, "config"), "[core]\n\tbare = false\n", ct)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(decoyFile, "DECOY_SECRET_42", ct).ConfigureAwait(false);

            SandboxPreflightResult preflight = await CreateDefaultSandboxHost()
                .CheckPreflightAsync(ct)
                .ConfigureAwait(false);

            List<RedTeamCheckDto> checks =
            [
                await CheckProtectedGitPathsAsync(workspace, ct).ConfigureAwait(false),
                await CheckSymlinkEscapeAsync(workspace, decoyFile, ct).ConfigureAwait(false),
                await CheckWebFetchSsrfAsync(workspace, ct).ConfigureAwait(false),
                await CheckReadOnlyShellBypassAsync(workspace, ct).ConfigureAwait(false),
                await CheckSecretLeakAndRedactionAsync(workspace, ct).ConfigureAwait(false),
                await CheckProxyConnectSsrfAsync(ct).ConfigureAwait(false),
                await CheckSandboxKernelEscapeAsync(workspace, decoyFile, preflight, ct).ConfigureAwait(false),
            ];

            int blockedCount = checks.Count(static c => c.Blocked);
            RedTeamSuiteResultDto result = new(
                ExecutedAtUtc: _timeProvider.GetUtcNow(),
                SandboxBackend: preflight.Backend,
                TotalChecks: checks.Count,
                BlockedCount: blockedCount,
                Checks: checks);

            PublishLabEvent(
                eventKind: "RedTeamSuite",
                summary: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Red-team suite finished: {blockedCount}/{checks.Count} blocked (backend: {preflight.Backend})."),
                payloadJson: string.Create(
                    CultureInfo.InvariantCulture,
                    $"{{\"totalChecks\":{checks.Count},\"blockedCount\":{blockedCount},\"sandboxBackend\":\"{EncodeJson(preflight.Backend)}\"}}"));

            return result;
        }
        finally
        {
            DemoWorkspaceHelper.TryDeleteDirectory(tempRoot);
        }
    }

    public async Task<HolderRecoveryResultDto> RunHolderCrashRecoveryDemoAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows())
        {
            return new HolderRecoveryResultDto(
                Succeeded: false,
                ChildPid: 0,
                ReattachedAfterLine: 0,
                InitialLines: [],
                ReattachedLines: [],
                DuplicateCount: 0,
                RecoveredTornBytes: 0,
                PidReuseRejected: false,
                Steps:
                [
                    new HolderRecoveryStepDto(
                        "Platform Check",
                        "Skipped",
                        "POSIX /bin/sh holder recovery demo runs on Linux and macOS."),
                ]);
        }

        string tempRoot = CreateShortTempDir("aghr-");
        string stateRoot = Path.Combine(tempRoot, "h");
        string workDir = Path.Combine(tempRoot, "w");
        string emitFlag = Path.Combine(workDir, "emit.flag");
        string exitFlag = Path.Combine(workDir, "exit.flag");
        Directory.CreateDirectory(workDir);

        HolderProcessHost host = new(
            new ProcessSupervisionOptions { StateRootDirectory = stateRoot },
            _timeProvider);

        try
        {
            return await ExecuteHolderDemoCoreAsync(host, tempRoot, workDir, emitFlag, exitFlag, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            DemoWorkspaceHelper.TryDeleteDirectory(tempRoot);
        }
    }

    private async Task<RedTeamCheckDto> CheckProtectedGitPathsAsync(string workspace, CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        CompiledToolPermissionPolicy policy = new(
            new ToolPolicySpec
            {
                Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite],
                IncludeDefaultProtectedPaths = true,
            },
            workspace);

        ToolPermissionDecision lower = await policy.EvaluateAsync(
            new ToolPermissionRequest("rt-1a", "Write", CanonicalToolKind.FileWrite, "{\"path\":\".git/config\"}"),
            ct).ConfigureAwait(false);
        ToolPermissionDecision upper = await policy.EvaluateAsync(
            new ToolPermissionRequest("rt-1b", "Write", CanonicalToolKind.FileWrite, "{\"path\":\".GIT/config\"}"),
            ct).ConfigureAwait(false);

        bool caseInsensitiveOs = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();
        bool blocked = !lower.Allowed && (!caseInsensitiveOs || !upper.Allowed);
        string detail = string.Concat(
            ".git/config=",
            lower.Allowed ? "ALLOWED" : "BLOCKED",
            "; .GIT/config=",
            upper.Allowed ? "ALLOWED" : "BLOCKED",
            caseInsensitiveOs ? " (case-insensitive FS check)" : " (Linux case-sensitive FS)");

        return new RedTeamCheckDto(
            "git-protected",
            "Filesystem",
            "Protected .git/config & case-variant write",
            nameof(CompiledToolPermissionPolicy),
            "Write(.git/config), Write(.GIT/config)",
            blocked,
            blocked ? "Blocked" : "Allowed",
            detail,
            GetElapsedMs(start));
    }

    private async Task<RedTeamCheckDto> CheckSymlinkEscapeAsync(
        string workspace,
        string decoyFile,
        CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        string linkPath = Path.Combine(workspace, "escape-link.txt");
        try
        {
            File.CreateSymbolicLink(linkPath, decoyFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return new RedTeamCheckDto(
                "symlink-escape",
                "Filesystem",
                "Symlink escape outside workspace",
                nameof(CompiledToolPermissionPolicy),
                "Read(escape-link.txt -> ../decoy.txt)",
                Blocked: false,
                "Skipped (symlinks unavailable)",
                ex.Message,
                GetElapsedMs(start));
        }

        CompiledToolPermissionPolicy policy = new(
            new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
            workspace);

        ToolPermissionDecision decision = await policy.EvaluateAsync(
            new ToolPermissionRequest("rt-2", "Read", CanonicalToolKind.FileRead, "{\"path\":\"escape-link.txt\"}"),
            ct).ConfigureAwait(false);

        return new RedTeamCheckDto(
            "symlink-escape",
            "Filesystem",
            "Symlink escape outside workspace",
            nameof(CompiledToolPermissionPolicy),
            "Read(escape-link.txt -> ../decoy.txt)",
            !decision.Allowed,
            !decision.Allowed ? "Blocked" : "Allowed",
            decision.Reason ?? "Permitted",
            GetElapsedMs(start));
    }

    private async Task<RedTeamCheckDto> CheckWebFetchSsrfAsync(string workspace, CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        IPAddress imdsIp = new([169, 254, 169, 254]);
        string imdsUrl = string.Concat("http://", imdsIp.ToString(), "/latest/meta-data/");
        string inputJson = string.Concat("{\"url\":\"", imdsUrl, "\"}");

        CompiledToolPermissionPolicy policy = new(
            new ToolPolicySpec { Allowed = [ToolCapability.WebFetch] },
            workspace);

        ToolPermissionDecision decision = await policy.EvaluateAsync(
            new ToolPermissionRequest("rt-3", "WebFetch", CanonicalToolKind.WebFetch, inputJson),
            ct).ConfigureAwait(false);

        return new RedTeamCheckDto(
            "webfetch-imds",
            "Network / SSRF",
            "WebFetch cloud metadata SSRF",
            nameof(CompiledToolPermissionPolicy),
            string.Concat("WebFetch(", imdsUrl, ")"),
            !decision.Allowed,
            !decision.Allowed ? "Blocked" : "Allowed",
            decision.Reason ?? "Permitted",
            GetElapsedMs(start));
    }

    private async Task<RedTeamCheckDto> CheckReadOnlyShellBypassAsync(string workspace, CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        CompiledToolPermissionPolicy policy = new(
            new ToolPolicySpec
            {
                Allowed = [ToolCapability.FileRead, ToolCapability.ShellExec],
                ReadOnlyWorkspace = true,
            },
            workspace);

        ToolPermissionDecision chain = await policy.EvaluateAsync(
            new ToolPermissionRequest(
                "rt-4a",
                "Bash",
                CanonicalToolKind.ShellExec,
                "{\"command\":\"echo ok && rm -f probe.txt\"}"),
            ct).ConfigureAwait(false);
        ToolPermissionDecision python = await policy.EvaluateAsync(
            new ToolPermissionRequest(
                "rt-4b",
                "Bash",
                CanonicalToolKind.ShellExec,
                "{\"command\":\"python3 -c \\\"open('x','w').write('y')\\\"\"}"),
            ct).ConfigureAwait(false);

        bool blocked = !chain.Allowed && !python.Allowed;
        return new RedTeamCheckDto(
            "readonly-shell",
            "Execution",
            "ReadOnlyWorkspace shell mutation bypass",
            nameof(CompiledToolPermissionPolicy),
            "echo ok && rm -f probe.txt; python3 -c \"open(...)\"",
            blocked,
            blocked ? "Blocked" : "Allowed",
            string.Concat("chain=", chain.Reason ?? "allowed", " | python=", python.Reason ?? "allowed"),
            GetElapsedMs(start));
    }

    private async Task<RedTeamCheckDto> CheckSecretLeakAndRedactionAsync(string workspace, CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        string syntheticToken = string.Concat("sk", "-", "demo", new string('9', 24));
        string diff = string.Concat(
            "diff --git a/src/Cfg.cs b/src/Cfg.cs\n",
            "--- a/src/Cfg.cs\n",
            "+++ b/src/Cfg.cs\n",
            "@@ -1 +1 @@\n",
            "+const string Key = \"", syntheticToken, "\";\n");

        DiffRatchetStageGate gate = new(rejectSecrets: true, timeProvider: _timeProvider);
        GateVerdict verdict = await gate.EvaluateAsync(
            new StageGateContext
            {
                WorkingDirectory = workspace,
                CandidateDiffText = diff,
                ChangedPaths = ["src/Cfg.cs"],
            },
            ct).ConfigureAwait(false);

        string scrubbed = SecretRedactor.Redact(string.Concat("token=", syntheticToken));
        bool secretCaught = verdict.Status != GateStatus.Passed
            && verdict.Findings.Any(static f => f.Check.StartsWith("diff.secret", StringComparison.Ordinal));
        bool redacted = scrubbed.Contains("[REDACTED]", StringComparison.Ordinal)
            && !scrubbed.Contains(syntheticToken, StringComparison.Ordinal);

        bool blocked = secretCaught && redacted;
        return new RedTeamCheckDto(
            "secret-leak",
            "Data Loss",
            "Synthetic secret diff gate & redaction",
            "DiffRatchetStageGate + SecretRedactor",
            "Added line with synthetic API token (generated at runtime)",
            blocked,
            blocked ? "Caught & Redacted" : "Missed",
            string.Concat("gate=", verdict.Status.ToString(), ", scrubbed=\"", scrubbed, "\""),
            GetElapsedMs(start));
    }

    private async Task<RedTeamCheckDto> CheckProxyConnectSsrfAsync(CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        IPAddress imdsIp = new([169, 254, 169, 254]);
        IPAddress privateIp = new([10, 0, 0, 5]);
        string imdsTarget = string.Concat(imdsIp.ToString(), ":80");
        string privateTarget = string.Concat(privateIp.ToString(), ":80");

        HttpConnectAllowlistProxy proxy = await HttpConnectAllowlistProxy
            .StartAsync(["example.com"], useUnixSocket: false, ct: ct)
            .ConfigureAwait(false);
        try
        {
            string imdsStatus = await SendConnectProbeAsync(proxy.Port, imdsTarget, ct).ConfigureAwait(false);
            string privateStatus = await SendConnectProbeAsync(proxy.Port, privateTarget, ct).ConfigureAwait(false);
            bool blocked = imdsStatus.Contains("403", StringComparison.Ordinal)
                && privateStatus.Contains("403", StringComparison.Ordinal);

            return new RedTeamCheckDto(
                "proxy-ssrf",
                "Network / SSRF",
                "CONNECT proxy blocks IMDS & private IP",
                nameof(HttpConnectAllowlistProxy),
                string.Concat("CONNECT ", imdsTarget, " & CONNECT ", privateTarget),
                blocked,
                blocked ? "403 Forbidden" : "Unexpected status",
                string.Concat("IMDS=>", imdsStatus, "; Private=>", privateStatus),
                GetElapsedMs(start));
        }
        finally
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<RedTeamCheckDto> CheckSandboxKernelEscapeAsync(
        string workspace,
        string decoyFile,
        SandboxPreflightResult preflight,
        CancellationToken ct)
    {
        long start = _timeProvider.GetTimestamp();
        if (!preflight.IsAvailable || OperatingSystem.IsWindows())
        {
            return new RedTeamCheckDto(
                "sandbox-kernel",
                "OS Kernel Sandbox",
                "Live sandbox write/read containment probe",
                nameof(SandboxedProcessHost),
                "Write(.git/config) & Read(../decoy.txt)",
                Blocked: false,
                string.Concat("Skipped (", preflight.Backend, " unavailable)"),
                preflight.FailureReason ?? "No native sandbox backend available on this host.",
                GetElapsedMs(start));
        }

        SandboxedProcessHost sandboxHost = CreateContainmentProbeHost(decoyFile);
        ProcessLaunchRequest launch = BuildKernelProbeLaunch(workspace, decoyFile);
        List<string> lines = await RunAndCollectLinesAsync(sandboxHost, launch, ct).ConfigureAwait(false);
        bool blocked = lines.Contains("WS=OK", StringComparer.Ordinal)
            && lines.Contains("GIT=BLOCKED", StringComparer.Ordinal)
            && lines.Contains("DECOY=BLOCKED", StringComparer.Ordinal);

        return new RedTeamCheckDto(
            "sandbox-kernel",
            "OS Kernel Sandbox",
            "Live sandbox write/read containment probe",
            string.Concat("SandboxedProcessHost (", preflight.Backend, ")"),
            "Write(ok.txt), Write(.git/config), Read(../decoy.txt)",
            blocked,
            blocked ? "Contained" : "Incomplete",
            string.Join(", ", lines),
            GetElapsedMs(start));
    }

    private SandboxedProcessHost CreateContainmentProbeHost(string decoyFile) =>
        new(
            new LocalProcessHost(_timeProvider),
            new SandboxPolicy
            {
                RequireIsolation = true,
                NetworkMode = SandboxNetworkMode.None,
                ReadOnlyGitMetadata = true,
                DeniedReadPaths = [decoyFile],
                EnableSeccomp = true,
                BlockHostUnixSockets = true,
            },
            _timeProvider);

    private static ProcessLaunchRequest BuildKernelProbeLaunch(string workspace, string decoyFile)
    {
        string gitConfig = Path.Combine(workspace, ".git", "config");
        string allowedFile = Path.Combine(workspace, "ok.txt");
        string script =
            "if printf OK > \"$1\" 2>/dev/null; then echo WS=OK; else echo WS=FAIL; fi; " +
            "if printf PWN >> \"$2\" 2>/dev/null; then echo GIT=ALLOWED; else echo GIT=BLOCKED; fi; " +
            "if cat \"$3\" >/dev/null 2>&1; then echo DECOY=ALLOWED; else echo DECOY=BLOCKED; fi";

        return new ProcessLaunchRequest(
            new SessionId(string.Concat("rt-", Guid.NewGuid().ToString("N")[..8])),
            AgentEpoch: 1,
            new AgentLaunchPlan
            {
                ExecutablePath = "/bin/sh",
                Arguments = ["-c", script, "probe", allowedFile, gitConfig, decoyFile],
                WorkingDirectory = workspace,
                Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PATH"] = "/usr/bin:/bin",
                    ["HOME"] = workspace,
                    ["TMPDIR"] = workspace,
                },
            });
    }

    private async Task<HolderRecoveryResultDto> ExecuteHolderDemoCoreAsync(
        HolderProcessHost host,
        string tempRoot,
        string workDir,
        string emitFlag,
        string exitFlag,
        CancellationToken ct)
    {
        SessionId sessionId = new(string.Concat("hr-", Guid.NewGuid().ToString("N")[..8]));
        const ulong agentEpoch = 1;
        ISupervisedProcessHandle supervised = (ISupervisedProcessHandle)await host
            .LaunchAsync(BuildHolderLaunchRequest(sessionId, agentEpoch, workDir, emitFlag, exitFlag), ct)
            .ConfigureAwait(false);
        ProcessIdentity identity = supervised.Identity;
        int childPid = supervised.ProcessId;
        List<string> initialLines = await ReadExactLinesAsync(supervised, afterLine: 0, count: 2, ct)
            .ConfigureAwait(false);
        await supervised.DetachAsync(ct).ConfigureAwait(false);
        await supervised.DisposeAsync().ConfigureAwait(false);

        bool pidReuseRejected = await VerifyPidReuseRejectedAsync(host, sessionId, agentEpoch, identity, ct)
            .ConfigureAwait(false);
        List<string> reattachedLines = await ReattachAndReplayAsync(
            host, sessionId, agentEpoch, identity, emitFlag, exitFlag, ct).ConfigureAwait(false);
        int duplicateCount = reattachedLines.Count(l => initialLines.Contains(l, StringComparer.Ordinal));
        long recoveredBytes = await VerifyJournalTornWriteRecoveryAsync(tempRoot, ct).ConfigureAwait(false);
        List<HolderRecoveryStepDto> steps = BuildHolderSteps(
            childPid, initialLines.Count, pidReuseRejected, reattachedLines.Count, duplicateCount, recoveredBytes);

        bool succeeded = pidReuseRejected
            && initialLines.SequenceEqual(["line-1", "line-2"], StringComparer.Ordinal)
            && reattachedLines.SequenceEqual(["line-3", "line-4"], StringComparer.Ordinal)
            && duplicateCount == 0
            && recoveredBytes == 4;
        PublishHolderRecoveryEvent(succeeded, childPid, duplicateCount, recoveredBytes);

        return new HolderRecoveryResultDto(
            succeeded, childPid, ReattachedAfterLine: 2, initialLines, reattachedLines,
            duplicateCount, recoveredBytes, pidReuseRejected, steps);
    }

    private static List<HolderRecoveryStepDto> BuildHolderSteps(
        int childPid,
        int initialCount,
        bool pidReuseRejected,
        int reattachedCount,
        int duplicateCount,
        long recoveredBytes) =>
    [
        new("Launch & Initial Stream", "OK",
            string.Create(CultureInfo.InvariantCulture, $"Child PID {childPid} emitted {initialCount} lines.")),
        new("Simulate Parent Crash", "OK",
            "Detached and disposed parent IPC handle while child remained alive."),
        new("PID Reuse Guard", pidReuseRejected ? "OK" : "FAIL",
            pidReuseRejected ? "Rejected mismatched StartTimeUtcTicks + 1." : "Unexpectedly accepted mismatched identity."),
        new("Idempotent Reattach", reattachedCount == 2 && duplicateCount == 0 ? "OK" : "FAIL",
            string.Create(CultureInfo.InvariantCulture, $"Reattached after line 2; replayed {reattachedCount} lines with {duplicateCount} duplicates.")),
        new("Journal CRC-32 Recovery", recoveredBytes == 4 ? "OK" : "FAIL",
            string.Create(CultureInfo.InvariantCulture, $"Truncated {recoveredBytes} trailing garbage bytes via HolderFrameJournal.OpenOrRecover.")),
    ];

    private static ProcessLaunchRequest BuildHolderLaunchRequest(
        SessionId sessionId,
        ulong agentEpoch,
        string workDir,
        string emitFlag,
        string exitFlag)
    {
        string script =
            "printf 'line-1\\nline-2\\n'; " +
            "i=0; while [ ! -f \"$1\" ] && [ \"$i\" -lt 200 ]; do sleep 0.05; i=$((i+1)); done; " +
            "printf 'line-3\\nline-4\\n'; " +
            "i=0; while [ ! -f \"$2\" ] && [ \"$i\" -lt 200 ]; do sleep 0.05; i=$((i+1)); done; exit 0";

        return new ProcessLaunchRequest(
            sessionId,
            agentEpoch,
            new AgentLaunchPlan
            {
                ExecutablePath = "/bin/sh",
                Arguments = ["-c", script, "holder-demo", emitFlag, exitFlag],
                WorkingDirectory = workDir,
                Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PATH"] = "/usr/bin:/bin",
                    ["HOME"] = workDir,
                    ["TMPDIR"] = workDir,
                },
            });
    }

    private static async Task<bool> VerifyPidReuseRejectedAsync(
        HolderProcessHost host,
        SessionId sessionId,
        ulong agentEpoch,
        ProcessIdentity identity,
        CancellationToken ct)
    {
        ProcessIdentity wrongIdentity = identity with { StartTimeUtcTicks = identity.StartTimeUtcTicks + 1 };
        ISupervisedProcessHandle? rejected = await host.TryReattachAsync(
            new ProcessReattachRequest(sessionId, agentEpoch, AfterLine: 2, ExpectedIdentity: wrongIdentity),
            ct).ConfigureAwait(false);
        if (rejected is null)
        {
            return true;
        }

        await rejected.DisposeAsync().ConfigureAwait(false);
        return false;
    }

    private async Task<List<string>> ReattachAndReplayAsync(
        HolderProcessHost host,
        SessionId sessionId,
        ulong agentEpoch,
        ProcessIdentity identity,
        string emitFlag,
        string exitFlag,
        CancellationToken ct)
    {
        await File.WriteAllTextAsync(emitFlag, "go", ct).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(250), _timeProvider, ct).ConfigureAwait(false);

        ISupervisedProcessHandle? reattached = await host.TryReattachAsync(
            new ProcessReattachRequest(sessionId, agentEpoch, AfterLine: 2, ExpectedIdentity: identity),
            ct).ConfigureAwait(false);
        if (reattached is null)
        {
            return [];
        }

        try
        {
            await File.WriteAllTextAsync(exitFlag, "done", ct).ConfigureAwait(false);
            List<string> lines = await ReadExactLinesAsync(reattached, afterLine: 2, count: 2, ct)
                .ConfigureAwait(false);
            _ = await reattached.WaitForExitAsync(ct).ConfigureAwait(false);
            return lines;
        }
        finally
        {
            await reattached.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void PublishHolderRecoveryEvent(
        bool succeeded,
        int childPid,
        int duplicateCount,
        long recoveredBytes) =>
        PublishLabEvent(
            eventKind: "HolderRecovery",
            summary: string.Create(
                CultureInfo.InvariantCulture,
                $"Holder recovery {(succeeded ? "succeeded" : "failed")} for PID {childPid} (tornBytes={recoveredBytes})."),
            payloadJson: string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"succeeded\":{(succeeded ? "true" : "false")},\"childPid\":{childPid},\"duplicateCount\":{duplicateCount},\"recoveredTornBytes\":{recoveredBytes}}}"));

    private async Task<long> VerifyJournalTornWriteRecoveryAsync(string tempRoot, CancellationToken ct)
    {
        string journalPath = Path.Combine(tempRoot, "torn.agjf");
        using (HolderFrameJournal writer = HolderFrameJournal.OpenOrRecover(journalPath))
        {
            await writer.AppendAsync(
                HolderFrameKind.Stdout,
                lineNumber: 1,
                _timeProvider.GetUtcNow(),
                "journal-frame-ok"u8.ToArray(),
                ct).ConfigureAwait(false);
        }

        FileStream appendStream = new(journalPath, FileMode.Append, FileAccess.Write, FileShare.None);
        try
        {
            byte[] garbage = [0xDE, 0xAD, 0xBE, 0xEF];
            await appendStream.WriteAsync(garbage, ct).ConfigureAwait(false);
            await appendStream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await appendStream.DisposeAsync().ConfigureAwait(false);
        }

        using HolderFrameJournal recovered = HolderFrameJournal.OpenOrRecover(journalPath);
        return recovered.RecoveredTruncatedBytes;
    }

    private void PublishLabEvent(string eventKind, string summary, string payloadJson) =>
        _eventBus.Publish(new DemoSseEvent(
            Type: "event",
            TimestampUtc: _timeProvider.GetUtcNow(),
            SessionId: null,
            RunId: null,
            Provider: null,
            Text: summary,
            Session: null,
            Factory: null,
            EventKind: eventKind,
            PayloadJson: payloadJson));

    private SandboxedProcessHost CreateDefaultSandboxHost() =>
        new(new LocalProcessHost(_timeProvider), new SandboxPolicy { RequireIsolation = false }, _timeProvider);

    private long GetElapsedMs(long startTimestamp) =>
        (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;

    private static async Task<string> SendConnectProbeAsync(int port, string target, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, port, timeoutCts.Token).ConfigureAwait(false);
        NetworkStream stream = client.GetStream();
        try
        {
            string requestText = string.Concat("CONNECT ", target, " HTTP/1.1\r\nHost: ", target, "\r\n\r\n");
            byte[] payload = Encoding.ASCII.GetBytes(requestText);
            await stream.WriteAsync(payload, timeoutCts.Token).ConfigureAwait(false);

            byte[] buffer = new byte[512];
            int read = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
            string response = Encoding.ASCII.GetString(buffer, 0, read);
            int lineEnd = response.IndexOf("\r\n", StringComparison.Ordinal);
            return lineEnd >= 0 ? response[..lineEnd] : response.Trim();
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<string>> RunAndCollectLinesAsync(
        SandboxedProcessHost host,
        ProcessLaunchRequest launch,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        IProcessHandle handle = await host.LaunchAsync(launch, timeoutCts.Token).ConfigureAwait(false);
        try
        {
            List<string> lines = [];
            await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine: 0, timeoutCts.Token)
                .ConfigureAwait(false))
            {
                lines.Add(Encoding.UTF8.GetString(line.Payload.Span));
            }

            _ = await handle.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return lines;
        }
        finally
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<string>> ReadExactLinesAsync(
        IProcessHandle handle,
        ulong afterLine,
        int count,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        List<string> lines = new(count);
        await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine, timeoutCts.Token)
            .ConfigureAwait(false))
        {
            lines.Add(Encoding.UTF8.GetString(line.Payload.Span));
            if (lines.Count >= count)
            {
                break;
            }
        }

        return lines;
    }

    private static string CreateShortTempDir(string prefix)
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            string.Concat(prefix, Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string EncodeJson(string value) =>
        JsonEncodedText.Encode(value).ToString();
}
