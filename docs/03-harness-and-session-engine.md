# 03 · Harness & Session Engine

This document specifies Ring 0's minimal **Harness** and **ProcessHost** contracts plus Ring 1's **Session Engine** — engineered for agnostic parity, ~250–350 lines per driver, zero idle RAM (`Sleep`), and maximum prompt-cache reuse (`Resume` / `Fork`).

---

## 1. The Minimal Harness & ProcessHost Contracts

### 1.1 Separation of Responsibilities

- **Drivers (`IHarnessDriver` / `IHarnessConnection`)** plan launches and translate numbered wire lines ↔ normalized `AgentEvent`s. They **never** spawn OS processes, **never** import NATS, and **never** own orchestration policy.
- **Process Hosts (`IProcessHost` / `IProcessHandle`)** own OS execution, clean environment injection, secret delivery (FD / `0600` file), signal groups, out-of-process crash survival (`HolderProcessHost`), and OS sandboxing (`bwrap`/Seatbelt).

```csharp
namespace AgentSdk.Abstractions.Hosting;

public sealed record CredentialBinding(
    string Name,
    string TargetEnvVar,
    CredentialDeliveryMode Mode,
    ReadOnlyMemory<byte> SecretBytes);

public enum CredentialDeliveryMode
{
    FileDescriptor = 1, // Preferred on Unix (e.g., CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR)
    RestrictedFile = 2, // 0600 file inside isolated session dir
}

public sealed record AgentLaunchPlan
{
    public required string ExecutablePath { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public required string WorkingDirectory { get; init; }
    /// <summary>Complete environment built from scratch — zero inherited host variables.</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }
    /// <summary>Per-session config/MCP/system-prompt files written atomically before spawn.</summary>
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> PreLaunchFiles { get; init; }
        = new Dictionary<string, ReadOnlyMemory<byte>>();
    public IReadOnlyList<CredentialBinding> Credentials { get; init; } = [];
}

public readonly record struct TimestampedLine(ulong LineNumber, DateTimeOffset ReadAtUtc, ReadOnlyMemory<byte> Payload);

public interface ILineWriter
{
    ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default);
}

public interface IProcessHandle : ILineWriter, IAsyncDisposable
{
    int ProcessId { get; }
    IAsyncEnumerable<TimestampedLine> ReadLinesAsync(ulong afterLine = 0, CancellationToken ct = default);
    IAsyncEnumerable<string> ReadStderrAsync(CancellationToken ct = default);
    Task SignalAsync(ProcessSignal signal, CancellationToken ct = default);
    Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default);
}

public interface IProcessHost
{
    Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default);
    Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default);
}
```

### 1.2 Minimal Harness Driver & Connection Contracts

```csharp
namespace AgentSdk.Abstractions.Harness;

public enum StartMode { Unspecified = 0, New = 1, Resume = 2, Fork = 3 }

public sealed record AgentCapabilities(
    bool SupportsResume,
    bool SupportsFork,
    bool SupportsStructuredOutput,
    bool SupportsImages,
    bool SupportsAudio,
    bool SupportsReasoningEffort,
    bool SupportsHttpMcp,
    bool SupportsStdioMcp,
    bool SupportsWarmMultiTurn)
{
    public bool SupportsConcurrentOAuthAccounts { get; init; } = true;
    public bool SupportsMcpImageResults { get; init; } = true;
    public bool SupportsFallbackModel { get; init; }
    public bool SupportsBackgroundTasks { get; init; }
}

public sealed record MaterializedBundle(
    string RootDirectory,
    string? PluginDirectory,
    string? SkillBinDirectory, // Prepended to session PATH so symlinked skill wrappers (e.g., bw-run) resolve everywhere
    string? AgentsFilePath,
    string? McpConfigPath,
    IReadOnlyDictionary<string, string> ExtraEnvironment);

public sealed record ToolPermissionRequest(
    string RequestId,
    string RawToolName,
    ToolCapability? CanonicalCapability,
    string InputJson);

public readonly record struct ToolPermissionDecision(
    bool Allowed,
    string? Reason = null,
    string? ModifiedInputJson = null);

public interface IRuntimePermissionCallback
{
    ValueTask<ToolPermissionDecision> EvaluateAsync(
        ToolPermissionRequest request,
        CancellationToken ct = default);
}

public sealed record HarnessStartSpec
{
    public required SessionId SessionId { get; init; }
    public required string VendorSessionId { get; init; }
    public string? SourceVendorSessionId { get; init; } // Required when Mode == Fork
    public required StartMode Mode { get; init; }
    public required ulong AgentEpoch { get; init; }
    public bool IsReattach { get; init; }
    public required string WorkingDirectory { get; init; }
    public required string ConfigDirectory { get; init; }
    public required string TempDirectory { get; init; }
    public string? Model { get; init; }
    public ReasoningEffort? Effort { get; init; }
    /// <summary>Frozen verbatim at session creation for prompt-cache determinism.</summary>
    public required string SystemPromptSnapshot { get; init; }
    /// <summary>Isolated per-session bundle materialized by AgentSdk.Capabilities (zero repo pollution).</summary>
    public MaterializedBundle? Bundle { get; init; }
    /// <summary>Disables in-harness background tasks (e.g. CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1) for deterministic turn completion.</summary>
    public bool DisableBackgroundTasks { get; init; } = true;
    public IReadOnlyList<string> AllowedTools { get; init; } = [];
    public IReadOnlyList<string> DisallowedTools { get; init; } = [];
    public IReadOnlyList<McpServerConfig> McpServers { get; init; } = [];
    public string? OutputJsonSchema { get; init; }
    public AccountId? AccountId { get; init; }
}

public interface IHarnessDriver
{
    AgentProviderId ProviderId { get; }
    AgentCapabilities StaticCapabilities { get; }
    AgentLaunchPlan PlanLaunch(HarnessStartSpec spec);
    Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default);
}

public interface IHarnessConnection
{
    AgentCapabilities NegotiatedCapabilities { get; }
    string VendorSessionId { get; }
    bool IsQuiet { get; }

    /// <summary>
    /// Feeds numbered stdout line from the process host. Replayed lines on reattach
    /// are deterministically skipped using <paramref name="lineNumber"/>.
    /// </summary>
    ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct = default);

    IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exit);
    ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default);
    ValueTask CancelTurnAsync(CancellationToken ct = default);
    ValueTask CloseAsync(CancellationToken ct = default);
}
```

### 1.3 Driver Reuse Hierarchy (2 Wire Engines Cover All 3 Harnesses)

```mermaid
classDiagram
    class IHarnessDriver {
        <<interface>>
        +ProviderId
        +StaticCapabilities
        +PlanLaunch(spec)
        +OpenConnectionAsync(spec, stdin, ct)
    }

    class HarnessDriverBase {
        <<abstract>>
        #ValidateSpec(spec)
        #BuildCleanEnvironment(spec)
        #PlanProviderLaunch(spec, env)*
    }

    class AcpHarnessDriverBase {
        <<abstract>>
        #CreateAcpConnection(spec, rpc)*
        +OpenConnectionAsync(spec, stdin, ct)
    }

    class AntigravityHarnessDriver {
        +ProviderId = antigravity
        #PlanProviderLaunch(spec, env)
        #CreateAcpConnection(spec, rpc)
    }

    class GrokHarnessDriver {
        +ProviderId = grok
        #PlanProviderLaunch(spec, env)
        #CreateAcpConnection(spec, rpc)
    }

    class ClaudeHarnessDriver {
        +ProviderId = claude
        #PlanProviderLaunch(spec, env)
        +OpenConnectionAsync(spec, stdin, ct)
    }

    IHarnessDriver <|.. HarnessDriverBase
    HarnessDriverBase <|-- AcpHarnessDriverBase
    HarnessDriverBase <|-- ClaudeHarnessDriver
    AcpHarnessDriverBase <|-- AntigravityHarnessDriver
    AcpHarnessDriverBase <|-- GrokHarnessDriver
```

- **`HarnessDriverBase`** enforces path validation, clean zero-inherited environment construction, isolated `HOME`/`XDG_*`/`ConfigDirectory`/`TempDirectory`, and credential binding rules once.
- **`JsonRpcConnection`** (in `AgentSdk.Hosting.Processes`) handles JSON-RPC 2.0 framing, outbound request/response correlation, inbound notifications, and cancellation once.
- **`AcpHarnessDriverBase` + `AcpHarnessConnectionBase`** implement ACP v1 once, serving **Antigravity**, **Grok Build**, and any future ACP-compliant CLI.
- **`ClaudeHarnessDriver`** speaks Claude's native `stream-json` directly (zero `claude-agent-acp` Node middleman).

### 1.4 Lean Wire Mapping Table (Deliberately Minimal)

| Primitive | Claude (`Harness.Claude`, `claude 2.1.357`) | Antigravity (`Harness.Antigravity`, `agy 1.6.3`) | Grok Build (`Harness.Grok`, `grok 1.0.116`) |
|---|---|---|---|
| **Transport** | NDJSON `stream-json` (`-p --input-format stream-json --output-format stream-json --verbose --include-partial-messages`) `[CONFIRMED]` | **ACP v1** JSON-RPC 2.0 (`agy acp --stdio --disable-telemetry`) `[CONFIRMED]` | **ACP v1** JSON-RPC 2.0 (`grok [--no-memory] [--disable-web-search] agent [--no-leader] [--model <m>] [--reasoning-effort <e>] [--plugin-dir <d>] stdio`) `[CONFIRMED]` |
| **Initialize** | `control_request: initialize` `[CONFIRMED]` | ACP `initialize` (`protocolVersion: 1`) `[CONFIRMED]` | ACP `initialize` (`protocolVersion: 1`) `[CONFIRMED]` |
| **New Session** | `--session-id <uuid>` `[CONFIRMED]` | ACP `session/new` `[CONFIRMED]` | ACP `session/new` `[CONFIRMED]` |
| **Resume Session** | `--resume <uuid>` `[CONFIRMED]` | ACP `session/resume` *(0 replay updates)* / `session/load` *(2 replay updates)* `[CONFIRMED]` | ACP `session/resume` / `session/load` `[CONFIRMED]` |
| **Fork Session** | `--resume <uuid> --fork-session` `[CONFIRMED]` | ACP `session/fork` *(distinct `sessionId`)* `[CONFIRMED]` | `_x.ai/session/fork` (`{sourceSessionId, sourceCwd, newCwd}` → `{newSessionId, parentSessionId, chatMessagesCopied, updatesCopied, planStateCopied}`; standard `session/fork` returns `-32601`) `[CONFIRMED]` |
| **Prompt Turn** | Stdin `user` NDJSON (text/images) `[CONFIRMED]` | ACP `session/prompt` *(returns `usage`: `inputTokens`, `outputTokens`, `thoughtTokens`, `cachedReadTokens`, `cachedWriteTokens`, `totalTokens`; `session/update:usage_update` emits `_meta.antigravity.turnUsage`)* `[CONFIRMED]` | ACP `session/prompt` *(`_meta.usage` includes `costUsdTicks` and `cacheCreationTokens`)* `[CONFIRMED]` |
| **Cancel Turn** | `control_request: interrupt` `[CONFIRMED]` | ACP `session/cancel` *(returns `stopReason: "cancelled"`)* `[CONFIRMED]` | ACP `session/cancel` `[CONFIRMED]` |
| **Close Session** | Close stdin / terminate group `[CONFIRMED]` | ACP `session/close` *(returns `{}`)* `[CONFIRMED]` | ACP `session/close` *(returns `_meta: {"x.ai/closeOutcome": "closed"}`)* `[CONFIRMED]` |
| **MCP Attach** | `--mcp-config <file> --strict-mcp-config` `[CONFIRMED]` | ACP `session/new.mcpServers` (`http`) `[CONFIRMED]` | ACP `session/new.mcpServers` (`http`/`sse`/stdio) `[CONFIRMED]` |
| **Telemetry / Isolation** | `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`, `DISABLE_TELEMETRY=1`, `DISABLE_AUTOUPDATER=1`, `ENABLE_CLAUDEAI_MCP_SERVERS=false`, `CLAUDE_CONFIG_DIR` `[CONFIRMED]` | `--disable-telemetry`, `HOME`-relative `--app-data-dir`, `--gemini-dir`; `authenticate(methodId="gemini-api-key")` with `GEMINI_API_KEY`; `agent-platform` requires `GOOGLE_CLOUD_PROJECT` + `GOOGLE_CLOUD_LOCATION` + ADC `[CONFIRMED]` | Isolated `HOME` + `GROK_HOME` (`hostHomeLeakedInInspect: false`, `decoyClaudeReferenced: false`), `--no-memory` *(top-level before `agent`)*; `auth_provider_command` requires `authenticate(methodId="grok.com")` (`auth_mode: "External"`) `[CONFIRMED]` |

> **Verified M0 Wire & Checkpoint Notes (2026-12-23):**
> - **`claude 2.1.357`:** `P-05` listed `vault-helper` in `system:init.skills`, connected HTTP MCP `probe_bus` (`tools/list`), and kept `git status` clean. *(Run `claude /login` before live turns if `~/.claude/.credentials.json` is expired.)*
> - **`agy 1.6.3`:** `P-01` confirmed `_meta.antigravity.systemPrompt.append` and canonical `tool_call` `name` (e.g., `read_file`, `run_command`, `call_mcp_tool`) emitted separately from display `title`. `agy acp` has **no `--model` CLI flag**; wiring `session/set_config_option` (`model`, `thought_level`) is tracked in **M4.1 (`#39`)**. `P-04` confirmed the minimal cross-host checkpoint is the single SQLite file **`conversations/<sessionId>.db`** (restores via `session/load` with 2 replay updates or `session/resume` with 0 replay updates).
> - **`grok 1.0.116`:** Top-level flags (`--no-memory`, `--disable-web-search`) **must** precede `agent`; agent flags (`--no-leader`, `--model`, `--reasoning-effort`, `--plugin-dir`) **must** sit between `agent` and `stdio`. Permission `toolCall` payloads carry the real tool name in `_meta["x.ai/tool"].name` (`run_terminal_command`, `web_fetch`, `use_tool` with `rawInput.tool_name` for MCP calls). Without `auth_provider_command`, Grok has a macOS Keychain fallback caveat.

> **Deliberately excluded from drivers:** Vendor-specific `AskUserQuestion`, `ExitPlanMode`, 15-event hook dialects, SDK-MCP bridges, rewind internals, and vendor-only messaging. Universal **Agents, Skills, MCP & Tooling** live in [04-universal-agents-skills-mcp-and-tooling.md](04-universal-agents-skills-mcp-and-tooling.md), and cross-model collaboration tools live in [05-worker-mcp-collaboration-bus.md](05-worker-mcp-collaboration-bus.md). Note: runtime tool-permission callbacks (`can_use_tool` on Claude, `session/request_permission` on Antigravity & Grok) **are** wired through `IRuntimePermissionCallback` so all three harnesses enforce the exact same compiled C# `IPermissionPolicy`.

---

### Safe Workspace Isolation Rules (`IProcessHost`)
- Clone each agent workspace via `git clone --no-local --reference <readonly-mirror>` rather than linked git worktrees so parallel agents never corrupt shared metadata or escape directory boundaries.
- Any host-side `git` command invoked against an agent-writable directory must disable agent-controlled hooks, fsmonitor, symlinks, external diff/pager, credential helpers, and unsafe protocols (`-c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.symlinks=false -c safe.bareRepository=explicit -c protocol.file.allow=never -c protocol.ext.allow=never -c diff.external= -c core.pager=cat -c credential.helper= -c gc.auto=0`, `--no-ext-diff`, `GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_GLOBAL=/dev/null`, `GIT_ALLOW_PROTOCOL=https:ssh`) or operate through a runner-owned `GIT_DIR` outside the writable tree.

---

### 1.5 Process Supervision, Resource Governance, Watchdogs & Circuit Breakers *(M5–M6)*

Autonomous CLI agents run arbitrary tools, compilers, and subprocesses. Ring 0 (`AgentSdk.Abstractions`, `AgentSdk.Hosting.Processes`) and Ring 1 (`AgentSdk.Session`, `AgentSdk.WorkQueue`) treat `IProcessHost` as a full supervisor, resource governor, and security boundary — not a bare `Process.Start` wrapper.

#### Cross-Platform Containment & Resource Limits (`#49`)
| Platform | Tree Containment (Zero Double-Fork Orphans) | Resource Caps & Telemetry | Hardening & Credential Delivery |
|---|---|---|---|
| **Linux** | Rootless **`cgroups v2`** scope (`systemd-run --user --scope` / delegated cgroupfs) with `memory.oom.group=1` and atomic **`cgroup.kill`**; fallback `-pgid` (`setpgid(0,0)`). | `memory.high`, `memory.max`, `memory.events` (`oom_kill` via `inotify`), `cpu.max`, `pids.max` (preferred over per-UID `RLIMIT_NPROC`), `prlimit64` (`RLIMIT_CORE=0`, `RLIMIT_NOFILE`, `RLIMIT_FSIZE`). | `prctl(PR_SET_NO_NEW_PRIVS, 1)`, `PR_SET_DUMPABLE=0`, `.NET 11` `KillOnParentExit` (parent-death anonymous pipe on `net10.0`; avoid `PR_SET_PDEATHSIG` on ThreadPool threads). Real Unix **`CredentialDeliveryMode.FileDescriptor`** via anonymous pipe + `.NET 11` `InheritedHandles`. |
| **Windows** | NativeAOT-safe `[LibraryImport]` Win32 **Job Object** (`SafeJobHandle`) with zero-race birth (`PROC_THREAD_ATTRIBUTE_JOB_LIST` on `.NET 11`, `CREATE_SUSPENDED` on `net10.0`) and `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. | `JOB_OBJECT_LIMIT_JOB_MEMORY`, `PROCESS_MEMORY`, `ACTIVE_PROCESS`, `DIE_ON_UNHANDLED_EXCEPTION` (suppresses WER dialogs), `JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP`. | Owner-only **NTFS `DirectorySecurity`/`FileSecurity` DACLs** (current user SID, inheritance disabled) and reparse-point checks on `.secrets`; classify Win32 memory exits (`0xC0000017`, `0xC000012D`, `8`) as `Oom`. |
| **macOS** | `POSIX_SPAWN_SETPGROUP` / `setpgid(0,0)` + `libproc` `proc_listchildpids` descendant tree reaper. | `proc_pid_rusage` (`RUSAGE_INFO_V4`) active polling of `ri_phys_footprint` & CPU time across descendants; `setrlimit(RLIMIT_CORE=0, RLIMIT_NOFILE, RLIMIT_FSIZE)`. | Terminate via `kill(-pgid, sig)` + descendant sweep; never rely solely on `Process.TotalProcessorTime` on ARM64 macOS (`dotnet/runtime#98121`). |

- **Signal escalation & exit classification:** `SIGINT`/`SIGTERM` targets the full cgroup/`-pgid`/Job → `GracefulShutdownTimeout` → `SIGKILL`/`TerminateJobObject`. `MonitorExitAsync` awaits bounded `_stdoutPumpTask` drain before resolving, distinguishes `SIGINT` from forced termination (clean exit `0` stays `Normal`), reads `memory.events` `oom_kill` before `status.Signal`, and maps `SIGSEGV`/`SIGABRT`/`SIGBUS`/`SIGILL`/`SIGFPE`/`SIGSYS` to `ProcessExitReason.Crash`.

#### Additive Contracts (`Abstractions.Hosting` & `Abstractions.Resilience`)

```csharp
public sealed record ProcessResourceLimits
{
    public long? MemoryHighBytes { get; init; }
    public long? MemoryMaxBytes { get; init; }
    public int? CpuQuotaPercent { get; init; }
    public int? PidsMax { get; init; }
    public int? MaxOpenFiles { get; init; }
    public long? MaxFileSizeBytes { get; init; }
    public long? MaxWorkspaceBytes { get; init; }
    public bool DisableCoreDumps { get; init; } = true;
}

public sealed record ProcessContainmentPolicy
{
    public ProcessResourceLimits Limits { get; init; } = new();
    public bool KillOnParentExit { get; init; } = true;
    public bool IsolateProcessGroup { get; init; } = true;
    public TimeSpan GracefulShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

public readonly record struct ProcessIdentity(
    long ProcessId,
    long StartTimeUtcTicks,
    long? HolderProcessId = null);

public interface IHostAdmissionController
{
    ValueTask<AdmissionDecision> TryAdmitProcessAsync(
        string workingDirectory, string? tempDirectory, CancellationToken ct = default);
    void ReleaseProcessSlot();
}

public interface ICrashLoopBreaker
{
    CircuitState GetState(string key);
    bool TryAcquireAttempt(string key, out CircuitLease? lease, out DateTimeOffset? retryAfterUtc);
    void RecordOutcome(CircuitLease lease, bool succeeded, bool isFastCrash, bool countsAsFailure);
}
```

#### Backpressure, 4-Tier Watchdogs & Circuit Breakers (`#50`)
- **Bounded pipes & priority control channel:** `LocalProcessHandle` bounds `_stdoutChannel` (`Wait` for OS pipe flow control) and `_stderrChannel` (`DropOldest` + capped `Utf8LinePipeReader`, eliminating unbounded `StreamReader.ReadLineAsync`). `SessionRuntime` separates priority control commands (`ProcessExited`, `WatchdogExpired`, `Close`, `Send`) from bounded `InboundLine` frames so stdout floods can **never** drop `ProcessExitedCommand`. `JsonRpcConnection` enforces `MaxPendingRequests` & `DefaultRequestTimeout`; `SessionRuntime`/`AcpHarnessConnectionBase` bound `MaxTurnOutputBytes`, `_cachedTurnResults`, `_pendingPrompts`, and prune `_toolNamesByCallId`.
- **4-tier `TimeProvider` watchdogs:** (1) `HandshakeTimeout` (spawn + ACP `initialize`/`session/*`/`session/set_config_option`); (2) `TurnStallTimeout` (`IProcessHandle.LastIoActivityUtc` + `PermissionEvaluationTimeout`); (3) `TurnTimeout` (`SendOptions.Timeout ?? DefaultTurnTimeout` → cancel → terminate → kill); (4) `MaxSessionLifetime` & `MaxProcessUptime`.
- **Crash-loop breakers (zero-dep NativeAOT-safe):** Sliding-window failure rate + `<2s` fast-crash streak keyed by both `session:<id>` and `provider:<id>`, exponential cooldown, and strict Half-Open single-probe exclusion (excludes quota, budget, interrupt, and normal exits). `InMemoryWorkQueue` enforces redelivery backoff, `MaxLeaseDuration`, periodic `ITimer` reaping, and bounded DLQ/idempotency retention.
- **Host admission control:** Pre-launch and `WorkQueue` checks enforce `MaxConcurrentProcesses`, `GC.GetGCMemoryInfo()` memory load watermarks, and `DriveInfo.AvailableFreeSpace` across `WorkingDirectory`, `TempDirectory`, and `.secrets` volumes.

#### Kernel Sandboxing (`SandboxedProcessHost`, M6.2 / `#43`) & Crash-Surviving Holders (`HolderProcessHost`, M6.1 / `#23`)
- **Linux sandbox:** `bwrap --die-with-parent --unshare-all --clearenv --new-session --proc /proc --dev /dev`, read-only system roots, explicit writable workspace mounts, optional read-only `.git`, `seccomp-bpf` (`PR_SET_NO_NEW_PRIVS`, block `mknod`/`ptrace`/raw host `AF_UNIX`), and `ProxySocketAllowlist` (host HTTP/SOCKS5 domain-allowlist proxy bridged via Unix socket + `socat`) or `PastaUserspaceNat` (`pasta`). Detects Ubuntu 24.04 AppArmor `kernel.apparmor_restrict_unprivileged_userns`; **fails closed** when isolation is required.
- **macOS sandbox:** Seatbelt (`sandbox-exec -p`) SBPL profile with `(deny default)`, read-only system/runtime roots, writable workspace/temp allowlist, `(deny file-write* (subpath "<WORKDIR>/.git"))`, credential read denials (`~/.ssh`, `~/.aws`, `~/.gnupg`), and loopback/proxy-only egress.
- **Detached holder (`conmon`/`containerd-shim` pattern):** Per-session holder with `PR_SET_CHILD_SUBREAPER` (Linux) / Job Object (Windows), single-user IPC (`0600` UDS `<104B` `sun_path` with `SO_PEERCRED`/`getpeereid`, or `PipeOptions.CurrentUserOnly` named pipe), CRC32-framed append-only journal with `ftruncate` torn-write recovery, PID-reuse guards (`pidfd_open` / `proc_pidinfo` / `GetProcessTimes` + `ProcessIdentity.StartTimeUtcTicks`), `DetachAsync()` / `RenewLeaseAsync()`, and a **dead-man parent lease TTL** that kills the child tree and zeroes `.secrets` if no worker reattaches.

#### Process & Resilience OpenTelemetry (`#52`)
Zero-dependency BCL `Meter`/`ActivitySource` constants in `AgentSdkDiagnostics`: `process.cpu.time`, `process.memory.usage`, `agentsdk.process.launches`, `agentsdk.process.exits`, `agentsdk.process.watchdog_kills`, `agentsdk.process.reattaches`, `agentsdk.circuit_breaker.transitions`, `error.type`, `process.exit.reason`, `watchdog.reason`, `circuit_breaker.state` *(keep `SessionId` and `process.pid` strictly on spans/logs — never as metric tags)*.

---

### 1.6 Multi-Account Credentials, Refresh Coordination & Harness Auth Strategies *(M5.5)*

Multi-account execution uses **immutable per-launch bindings** (`AccountId` + `IAccountCredentialStore.ResolveAsync`), never mutable host-global account switching. `SessionSnapshot` stores name-only `AccountId` references so rotating a token in the store takes effect on the next wake or resume without rewriting session state.

#### Three Harness Auth Strategies (Deliberately Not One-Size-Fits-All)

| Harness | Primary Headless / Fleet Mode | Alternative Modes | Key Hazards & Guarantees |
|---|---|---|---|
| **Claude Code (`claude`)** | **`StaticOAuthToken`** (`claude setup-token` ~365d static token): Unix + `.NET 11` delivers zero-disk via `CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR` anonymous pipe (`CredentialDeliveryMode.FileDescriptor`). | `ApiKey` (`ANTHROPIC_API_KEY`), `AuthFile` (`.credentials.json` + `.claude.json`), `ManagedProfileDirectory` (`CLAUDE_CONFIG_DIR`). | **No refresh races** with `setup-token` (`refreshToken: ""`, far-future `expiresAt`). Scrubs `ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN` before applying OAuth. **macOS Keychain hashing pitfall:** `CLAUDE_CONFIG_DIR` hashes into `"Claude Code-credentials-<sha256_8>"` — always canonicalize paths (strip trailing slashes) and never export `CLAUDE_CONFIG_DIR=$HOME/.claude` for the default slot. On non-FD fallback, never pass a file path in `*_FILE_DESCRIPTOR` (use `FallbackValueEnvVar` or throw `AgentStartupException`). Opt-in `AllowAccountSwitchOnResume` appends `--allow-account-switch` on `StartMode.Resume`. |
| **Grok Build (`grok`)** | **`ManagedProfileDirectory`** (`GROK_HOME` + `--no-leader`) or **`ExternalTokenCommand`** (`[auth] auth_provider_command` in `$GROK_HOME/config.toml`). | `ApiKey` (`XAI_API_KEY`), `AuthFile` (`$GROK_HOME/auth.json`). | `GROK_HOME` fully isolates `auth.json`, `config.toml`, `sessions/`, and `leader.sock` with zero global OS keyring collisions. Always pair with `--no-leader` so launches never attach to a host leader under a different account. `auth_provider_command` enables single-flight brokered refresh (`GROK_AUTH_EXPIRED=1`). |
| **Antigravity (`agy`)** | **`ApiKey`** (`GEMINI_API_KEY`), **`ApplicationDefaultCredentials`** (`AGY_ADC_AUTH=true` + `GOOGLE_CLOUD_PROJECT` / `GOOGLE_CLOUD_LOCATION`), or **file-isolated `AuthFile`** (`AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`). | `ManagedProfileDirectory` (`HOME` + absolute `--gemini-dir` / `--app-data-dir antigravity-cli`). | **`SupportsConcurrentOAuthAccounts = true` (`agy 1.6.3`):** sets `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1` and stages legacy `antigravity-oauth-token` (plus `antigravity-oauth-token-unified` and empty `0600` `antigravity-unified-session` marker when `"unified": true`, preserving unknown fields) under the isolated session `HOME`, never invoking `/usr/bin/security`. Post-exit rotated token bytes commit through `SingleFlightOAuthRefreshCoordinator`. Live two-identity refresh isolation remains `[NEEDS-PROBE]`. |

#### Single-Flight OAuth Refresh Coordination (`IOAuthRefreshCoordinator`)
Interactive OAuth providers use **single-use rotating refresh tokens** (`invalid_grant` / family revocation on parallel replay). `SingleFlightOAuthRefreshCoordinator` prevents races without polling:
1. Keyed in-process `SemaphoreSlim` per `(AgentProviderId, AccountId)`.
2. Re-reads current `AccountAuthMaterial.VersionTag` inside the lock; if another caller already rotated it, returns **`OAuthRefreshStatus.AdoptedExisting`** without calling the provider.
3. Distinguishes **`PreWireFailed`** (safe to release and retry) from **`OutcomeUnknown`** (post-wire timeout/ambiguous response — **fails closed** and blocks automatic refresh retries until `ResetUnknownOutcome` is called explicitly).
4. Persists rotated tokens atomically via `IAccountCredentialStore.TryCommitRefreshedAsync(updated, expectedVersionTag)` (`0600` Unix / NTFS DACL Windows `mktemp` + `File.Move`).

#### Preflight Auth & Quota Probes (`IAccountAuthProbe`, `IQuotaProbe`)
Launch credentials are strictly decoupled from billing/quota probes:
- **`ClaudeAuthStatusProbe`:** runs `claude auth status --json` (zero-turn preflight returning `loggedIn`, `authMethod`, `loginExpiresAt`). No standalone non-turn quota CLI exists; rely on inline `rate_limit_event` frames.
- **`AntigravityUsageQuotaProbe`:** runs `agy usage --json` with `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1` and staged OAuth files under the probe `HOME`, parsing the `agy 1.6.3` `command.data.groups[]` schema (`remaining_fraction` / `reset_time`) with fallback to legacy `models[].buckets[]`.
- **`GrokUsageQuotaProbe`:** runs `grok usage --json` with isolated `GROK_HOME` to parse plan usage windows when available.

---

## 2. Session Lifecycle & Token Economics (`Warm` → `Sleep` → `Resume` → `Fork`)

`Warm`, `Sleep`, `Resume`, and `Fork` are first-class **performance and token-efficiency primitives**, not optional nice-to-haves:

```mermaid
stateDiagram-v2
    [*] --> Starting: Create / Wake / Fork
    Starting --> WarmIdle: Harness Ready
    WarmIdle --> RunningTurn: Prompt / Inbox Wake
    RunningTurn --> WarmIdle: Turn Completed (Stay Warm)
    RunningTurn --> WaitingExternal: MCP Yield (ask_human / submit_plan / await_subagents)
    RunningTurn --> AsleepIdle: Quota Limit Hit (wakeAtUtc set)
    WarmIdle --> AsleepIdle: Idle Timeout (default 2-5 min) / Explicit Sleep
    WaitingExternal --> AsleepIdle: Process Exits Cleanly (0 MB RAM)
    AsleepIdle --> Starting: Inbound Reply / Join Done / Retry -> Resume(vendorSessionId)
    WarmIdle --> Forking: Fork(newBranch, accountAffinity)
    AsleepIdle --> Forking: Fork While Parked (Zero Parent Wake)
    Forking --> WarmIdle: Child Starts via Fork(sourceVendorSessionId)
    WarmIdle --> Closed: Close(reason)
    AsleepIdle --> Closed: Close(reason) / Retention Expired
    Closed --> [*]
```

### Why All Four Matter in a Software Factory

1. **`Warm` (0 ms turn-to-turn overhead):** During tight `Implement ↔ Verify` feedback loops (where compiler/test results return in seconds), keeping the process warm eliminates CLI boot latency and keeps MCP connections hot.
2. **`Sleep` (0 MB idle RAM):** Waiting on a human review, a peer agent reply, a subagent join, or a rate-limit reset exits the CLI process cleanly. A single 16 GB worker VM can hold **hundreds of parked factory sessions** while only the 4–8 actively executing turns occupy RAM.
3. **`Resume` (Instant wake + cached history):** Inbound replies, approvals, or stage-gate findings wake the session via `Resume(vendorSessionId)` with full conversation history intact.
4. **`Fork` (The token multiplier):**
   - *Warm once, fan out N ways:* One discovery session spends 60k tokens exploring a repo and schemas → `Fork` 3 children onto 3 isolated git branches → all 3 read the shared 60k prefix at **cache-read pricing (~10%)** with near-instant TTFT.
   - *Clean rollback:* Fork before a risky refactor; if `Verify` fails twice, discard the polluted fork and branch cleanly from the pre-refactor session.
   - *Cross-model handoff:* Native `Fork` is same-vendor/same-account. Handing work across models (e.g., Claude Architect → Grok Builder) passes structured run artifacts (`BRIEF.md`, `PLAN.md`) + git branch instead of raw vendor transcripts.

### The 3 Prompt-Cache Preservation Invariants

1. **Frozen Byte-Identical Prefix:** `SystemPromptSnapshot` is rendered once at creation and stored verbatim — no dynamic timestamps, hostnames, or run counters ahead of message history. Worker HTTP MCP tool definitions and JSON Schema properties are emitted in **strictly sorted lexicographic order** on every reconnect.
2. **Sticky `AccountId`, Canonical Workspace Path & `<5m` Fork Window:** Vendor prompt caches are account-bound and sensitive to workspace path drift. `Resume` and `Fork` always preserve the parent's `AccountId` and restore workspaces at the canonical slot path whenever possible. On Claude Code, main subscription sessions receive a `1h` prompt-cache TTL whereas **forks and subagents receive only a `5m` TTL** — so forked child sessions should dispatch immediately inside the `5m` warm window (see `p1` scheduling in [06-orchestration-gates-and-queues.md](06-orchestration-gates-and-queues.md)).
3. **Observable `CacheReadRatio`:** Every `UsageObservedEvent` computes:
   ```text
   CacheReadRatio = CacheReadTokens / (InputTokens + CacheReadTokens + CacheWrite5mTokens + CacheWrite1hTokens)
   ```
   When a resumed or forked session finishes turn 1 with `CacheReadRatio == 0` despite non-empty prior history, `SessionRuntime` emits a `NoticeEvent` with code `cache.miss_on_resume` so silent cache regressions surface immediately in telemetry.

---

## 3. Unified Event Model & Single-Writer Actor

### 3.1 Polymorphic `AgentEvent` Hierarchy (Source-Gen JSON, AOT-Safe)

Every durable event receives a contiguous JetStream/store `Sequence` (`1..N`). Volatile live-only events (`ContentDeltaEvent`, `FlowControlEvent`) carry `Sequence == 0` and never bloat durable journals.

```csharp
namespace AgentSdk.Abstractions.Events;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(SessionStateChangedEvent), "state")]
[JsonDerivedType(typeof(TurnEvent), "turn")]
[JsonDerivedType(typeof(TranscriptItemEvent), "item")]
[JsonDerivedType(typeof(ContentDeltaEvent), "delta")]
[JsonDerivedType(typeof(InteractionRequestedEvent), "interaction_requested")]
[JsonDerivedType(typeof(InteractionResolvedEvent), "interaction_resolved")]
[JsonDerivedType(typeof(SendAdmittedEvent), "send_admitted")]
[JsonDerivedType(typeof(UsageObservedEvent), "usage")]
[JsonDerivedType(typeof(QuotaObservedEvent), "quota")]
[JsonDerivedType(typeof(AgentProcessEvent), "agent_proc")]
[JsonDerivedType(typeof(NoticeEvent), "notice")]
[JsonDerivedType(typeof(FlowControlEvent), "flow")]
public abstract record AgentEvent
{
    public required SessionId SessionId { get; init; }
    /// <summary>1..N for durable journaled events; 0 for volatile live-only events.</summary>
    public ulong Sequence { get; init; }
    public required string JournalEpoch { get; init; }
    public ulong WorkerEpoch { get; init; }
    public ulong AgentEpoch { get; init; }
    public ulong SourceLine { get; init; }
    public DateTimeOffset SourceTimestampUtc { get; init; }
    public DateTimeOffset PublishedAtUtc { get; init; }
    /// <summary>Deterministic idempotency key: "{sessionId}:a{agentEpoch}:L{srcLine}:{idx}".</summary>
    public required string EventId { get; init; }
}

public enum SessionState
{
    Unspecified = 0,
    Starting = 1,
    WarmIdle = 2,
    RunningTurn = 3,
    WaitingExternal = 4,
    AsleepIdle = 5,
    Closed = 6,
}

public enum TurnOutcome
{
    Unspecified = 0,
    Success = 1,
    Error = 2,
    Interrupted = 3,
    QuotaLimit = 4,
    MaxTurns = 5,
    BudgetExceeded = 6,
    Yielded = 7, // Clean turn end triggered by MCP Yield-and-Hibernate
    ProcessExit = 8,
}

public sealed record SessionStateChangedEvent : AgentEvent
{
    public required SessionState State { get; init; }
    public string? Detail { get; init; }
    public string? SleepReason { get; init; } // "idle", "yield", "quota", "explicit"
    public DateTimeOffset? WakeAtUtc { get; init; }
}

public sealed record TurnEvent : AgentEvent
{
    public required string TurnId { get; init; }
    public required bool IsCompleted { get; init; }
    public string? PromptKey { get; init; }
    public TurnOutcome Outcome { get; init; }
    public string? StopReason { get; init; }
    public long DurationMs { get; init; }
    public DateTimeOffset? QuotaResetAtUtc { get; init; }
    public string? StructuredOutputJson { get; init; }
}

public sealed record TranscriptItemEvent : AgentEvent
{
    public required string ItemId { get; init; }
    public required string Kind { get; init; } // "user", "assistant_text", "thinking", "tool_call", "tool_result"
    public required bool IsCompleted { get; init; }
    public string? Text { get; init; }
    public string? ToolName { get; init; }
    public string? ToolInputJson { get; init; }
    public bool IsError { get; init; }
    public string? ToolCallId { get; init; }
}

public sealed record ContentDeltaEvent : AgentEvent
{
    public required string ItemId { get; init; }
    public required ulong ByteOffset { get; init; }
    public required string DeltaText { get; init; }
}

public sealed record InteractionRequestedEvent : AgentEvent
{
    public required string InteractionId { get; init; } // "{sessionId}/a{agentEpoch}/{seq}"
    public required string Kind { get; init; } // "question", "plan_approval", "approval", "subagent_wait"
    public required string Title { get; init; }
    public string? PayloadJson { get; init; }
    public IReadOnlyList<InteractionOption> Options { get; init; } = [];
}

public sealed record InteractionResolvedEvent : AgentEvent
{
    public required string InteractionId { get; init; }
    public required string Outcome { get; init; } // "selected", "answered", "approved", "rejected", "cancelled"
    public string? OptionId { get; init; }
    public string? ResolvedBy { get; init; }
    public string? FeedbackJson { get; init; }
}

public sealed record SendAdmittedEvent : AgentEvent
{
    public required string SendKey { get; init; }
    public required string Verb { get; init; } // "prompt", "inbox_delivery", "interrupt"
    public string? Text { get; init; }
    public string? SenderId { get; init; }
    public int HopCount { get; init; }
}

public sealed record UsageObservedEvent : AgentEvent
{
    public required string TurnId { get; init; }
    public required string Model { get; init; }
    public ulong InputTokens { get; init; }
    public ulong OutputTokens { get; init; }
    public ulong CacheReadTokens { get; init; }
    public ulong CacheWrite5mTokens { get; init; }
    public ulong CacheWrite1hTokens { get; init; }
    public ulong ContextWindowTokens { get; init; }
    public decimal? EstimatedCostUsd { get; init; }
    public bool IsTurnTotal { get; init; }
}

public sealed record QuotaObservedEvent : AgentEvent
{
    public required AgentProviderId Provider { get; init; }
    public required AccountId AccountId { get; init; }
    public required string Status { get; init; } // "allowed", "warning", "rejected"
    public string? LimitingWindow { get; init; }
    public double? Utilization { get; init; }
    public DateTimeOffset? ResetsAtUtc { get; init; }
}

public sealed record AgentProcessEvent : AgentEvent
{
    public required string Phase { get; init; } // "spawned", "ready", "reattached", "exited"
    public long? ProcessId { get; init; }
    public string? VendorSessionId { get; init; }
    public string? AgentVersion { get; init; }
    public ProcessExitReason ExitReason { get; init; }
    public int? ExitCode { get; init; }
}

public sealed record NoticeEvent : AgentEvent
{
    public required string Level { get; init; } // "info", "warning", "error"
    public required string Code { get; init; }  // e.g., "cache.miss_on_resume", "policy.denied"
    public required string Message { get; init; }
    public string? DataJson { get; init; }
}

public sealed record FlowControlEvent : AgentEvent
{
    public required string Kind { get; init; } // "heartbeat", "replay_complete", "resync_required", "evicted"
    public ulong HeadSequence { get; init; }
    public string? Detail { get; init; }
}
```

### 3.2 Pure `SessionFold` & Single-Writer `SessionRuntime` Actor

- **`SessionFold.Apply(SessionSnapshot state, AgentEvent evt) -> SessionSnapshot`** is a 100% pure, side-effect-free reducer. Replaying a session's durable journal from sequence `1..N` produces the exact same `SessionSnapshot` on any worker or client.
- **`SessionRuntime`** (modeled after a single-goroutine actor) owns one `Channel<SessionCommand>` per live session:
  - Processes commands strictly sequentially: inbound harness stdout lines, client sends, MCP yields/resolutions, idle/quota ticks, and shutdown signals.
  - **No lock is ever held across journal I/O or process writes.**
  - Readers (`CurrentSnapshot`, `WatchEventsAsync`) observe lock-free immutable `SessionSnapshot` references published atomically after each durable append.
  - Persists through minimal `ISessionJournal` and `ISessionRegistry` interfaces (`InMemorySessionStore` built into `AgentSdk.Session`; `NatsSessionStore` provided by `AgentSdk.Nats`, implemented in **M7/M11**).

### 3.3 M10–M12 Runtime, Sandbox, Holder & Mobility Hardening (Implemented & Verified)

- **Probe-Gated CLI Rule (`#60`, `#73`, `#75`):** Historical observations from older CLI releases are **never** applied blindly. Any CLI-specific flag, env var, or workaround must first be reproduced against the currently pinned binaries (`claude 2.1.357`, `agy 1.6.3`, `grok 1.0.116`) via `ScratchCliHandshakeTests` / `eng/probes/run-milestone0-live-probes.py`, prefer stable public flags over private RPCs (per Charter §2 Agnostic Parity), and be re-probed whenever the SHA-256 CLI pin store upgrades a binary so obsolete workarounds retire cleanly.
  - Confirmed on current CLI help/probes: `--session-mirror` is absent from public `claude 2.1.357 --help` (do not rely on it); `grok 1.0.116` `grok usage --json` (without `SESSION_ID`) requires the daemon route and fails on the shell route (use `grok usage <session-id>` for persisted session JSON); `grok 1.0.116` ACP `mcpServers` already connects HTTP MCP servers (`P-05`), making `grok-home/mcp_config.json` unused; `grok 1.0.116` exposes top-level-only `--no-plan`, `--no-subagents`, `--rules`, `--system-prompt-file`, `--tools`, and `--disallowed-tools` (while `--no-leader` is `agent`-level only); `grok 1.0.116` `_x.ai/session/fork` requires a post-fork `session/load` before prompting (`-32602` otherwise); `claude 2.1.357` `CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR` works in normal mode but is silently ignored under `--bare`; and `agy 1.6.3` `_meta.antigravity.systemPrompt.append` is additive on `session/fork` and `session/resume` (do not resend static append).
- **Accounting, Human-Wait Safety & Epochs (`M10.1`, `#59`):**
  - Token-first costing via dated `IModelPricingCatalog` separating `CacheWrite5mTokens` and `CacheWrite1hTokens`, paired with probe-verified per-process-epoch `total_cost_usd` delta normalization in `ClaudeHarnessConnection` / `SessionRuntime` / `SessionFold` (preventing quadratic over-counting).
  - Exempt `WaitingExternal` and pending human interactions from `MaxSessionLifetime`, `PermissionEvaluationTimeout`, and `DefaultTurnTimeout`; preserve `WaitingExternal` in `TransitionAfterTurnAsync`; decouple `can_use_tool` off the single-writer actor loop so `Interrupt`/`Sleep`/`Close` stay responsive; make `HandleResolveInteractionAsync` idempotent with existence and TTL checks.
  - Separate `JournalEpoch`, `AgentEpoch`, and `WorkerEpoch`; emit `FlowControlEvent`; page `NatsAgentSession.StreamTurnAsync` past 1,000 events; bound `SessionSnapshot.AdmittedSendKeys`.
- **Concurrent Antigravity OAuth (`M10.7`, `#80`):** Implemented in `AntigravityHarnessDriver`, `AntigravityUsageQuotaProbe`, `LocalProcessHost` (`0600` pre-launch files on Unix), and `SessionRuntime` (post-exit rotated auth-file commit via `SingleFlightOAuthRefreshCoordinator`). Sets `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, canonical `HOME`, absolute `--gemini-dir`, and legacy/unified token staging; `SupportsConcurrentOAuthAccounts = true`. Live two-identity refresh-write isolation remains `[NEEDS-PROBE]` (covered by opt-in `AGENTSDK_RUN_LIVE_AUTH_PROBES=1` probe).
- **Cross-`ConfigDirectory` Fork & Capability Parity (`M10.2`, `#60`):**
  - Stage parent transcript/session artifacts into the isolated child `ConfigDirectory` before `StartMode.Fork`, and extend `LiveHarnessCompatibilitySmokeTests` to execute a real post-`ForkAsync` turn.
  - Fix `ToolPolicyCompiler` Grok native tool names (`run_terminal_command`, `search_replace`, `view_file`, `use_tool`), convert parenthesized `disallowedTools` in `ClaudeMarkdownImporter` into `DeniedShellPatterns`, re-check `permissions.deny` on `updatedInput`, classify `terminal_reason: aborted_*` as `TurnOutcome.Interrupted`, and add FD API-key delivery + auth env scrubbing.
- **Out-of-Process Holder, Kernel Sandboxes & SSRF (`M10.3` `#61`, `M10.4` `#62`, `M12.3` `#75`):**
  - Populate `HolderExecutablePath` in `AddAgentWorker` (self-exec `HolderDaemon`), fail closed when out-of-process supervision is requested, and invoke `EnumerateOrphansAsync` reattach/reap in `AgentWorkerService.StartAsync`.
  - Linux: launch `bwrap` outermost with `pasta --userns/--netns -t none -u none -T none -U none --no-map-gw -4`, wire `WithProxyEnvironment` + TCP-to-Unix bridge + allowlisted proxy socket in `seccomp`, deliver secrets via FD/pipe (never `--setenv`), add ancestor writable self-binds + protected paths, isolate `/etc/resolv.conf` + `--tmpfs /run`, and enforce per-agent cgroup `memory.max`.
  - macOS Seatbelt: emit ancestor `file-write-unlink` denies, general `ProtectedPaths`, `com.apple.coreservices.*` / `/usr/bin/security` / `/usr/bin/open` denies, and restrict `LoopbackOnly` strictly to `AllowedLoopbackPorts`. Enforce canonical `realpath` + ancestor symlink checks on `WorkingDirectory` and `ConfigDirectory`.
  - Shared SSRF IP classifier blocking loopback, link-local, RFC 1918 private ranges, RFC 6598 CGNAT (`100.64/10`), IPv6 ULA, `::/96`, NAT64 (`64:ff9b::/96`), 6to4 (`2002::/16`), Teredo, multicast, and host interface IPs; port pinning & idle tunnel timeout on `HttpConnectAllowlistProxy`; DNS resolution check in `CompiledToolPermissionPolicy.ValidateWebFetchUrl`; Docker/Podman socket bind guard in `SandboxPolicy`; non-Bearer patterns in `SecretRedactor`.
  - Optional harness-agnostic TLS-MITM egress credential-swap proxy (`#75`) keeps real API keys/OAuth tokens strictly inside the host proxy process.
- **Rolling-Upgrade Wire Leniency (`M10.6`, `#64`):** Reserve `0` for `*_UNSPECIFIED` (including `ProcessExitReasonProto`), decode unknown enums/`oneof`/`$type` leniently across Protobuf and JSON contexts, and run `buf breaking` (`WIRE_JSON`) + a frozen two-way wire corpus in CI.
- **Cross-Host `SleepAsync()` Session Checkpoints (`M11.5`, `#70`):** Right after `CloseProcessAsync` inside `SessionRuntime.HandleSleepAsync`, stream credential-free checkpoints (`*.lock`, logs, and host `skill-bin/` stripped) to `<P>_ARTIFACTS` at immutable `ckpt.<sid>.<agentEpoch>.<sha256>` with atomic `AddLinkAsync` alias `ckpt.latest.<sid>`. Remap `<encoded-cwd>` on restore for `claude` and `grok`; snapshot the minimal verified `conversations/<sessionId>.db` SQLite set for `agy`.
- **SHA-256 CLI Pin Store, Model Catalog & Offline Presets (`M12.1`, `#73`):** `Sha256CliPinStore`, `CliModelCatalogValidator`, and `OfflineToolchainEnvironment` verify pinned executable digests outside auto-updater directories, reject unknown or deprecated model identifiers pre-launch, and apply cross-ecosystem telemetry/offline opt-outs. See [09-testing-and-verification.md](09-testing-and-verification.md) for the pin-bump re-probe workflow.
- **In-Loop Hook Shim & Egress Credential-Swap Proxy (`M12.3`, `#75`):** `UnixSocketToolHookShim` enforces bounded `PreToolUse` / `PostToolUse` / `PostToolBatch` file-integrity and callback checks over an `AF_UNIX` socket; `ClaudeHookConfigBuilder` generates opt-in `--settings` stanzas; and `EgressCredentialSwapProxy` keeps real API keys and OAuth tokens strictly inside the host proxy process while scrubbing response leaks.
- **Attach Bundle Re-Materialization (`M12.4`, `#76`):** `DirectAgentClient.AttachSessionAsync` automatically re-materializes missing per-session config directories from registered capabilities before resuming or waking a session.

### 3.4 Cross-Harness Background Tasks, Autonomous Turns & Startup/Cost Hardening (`v0.1.0-preview.3`)

- **Ring 0 Contracts (`AgentSdk.Abstractions`):** Added `TurnOrigin` (`User = 0`, `Autonomous = 1`), `BackgroundTaskStatus`, `BackgroundTaskInfo`, `BackgroundTasksChangedEvent` (full replace-snapshot semantics), `TurnEvent.Origin` / `TurnResult.Origin`, `SessionSnapshot.{ActiveBackgroundTasks, CompletedAutonomousTurns}`, `AgentCapabilities.SupportsBackgroundTasks` (`true` on Claude and Grok, `false` on Antigravity), and `AgentSessionOptions.{BackgroundTaskHoldTimeout, AutonomousTurnGraceWindow}`.
- **Session Runtime (`AgentSdk.Session`):**
  - Folds `BackgroundTasksChangedEvent` snapshots deterministically into `SessionSnapshot.ActiveBackgroundTasks`.
  - Counts **user turns only** toward `CompletedTurns` / `MaxTurns` while accruing both `User` and `Autonomous` turn spend into `TotalSpentUsd`.
  - Parks and drains incoming user `SendAsync` calls behind in-flight autonomous follow-up turns and the `AutonomousTurnGraceWindow`, while allowing immediate sends when background tasks run outside an autonomous turn or grace window.
  - Defers idle sleep and `MaxProcessUptime` recycling while background tasks or grace windows are active (monotonic hold timer + generation-token grace timer), enforces autonomous budget caps, exposes `OnVolatileEvent`, and releases leases on launch-plan failure.
- **Harnesses & Wire Sync:** Claude handles `command_lifecycle`, repeated `system/init`, `background_tasks_changed`, autonomous follow-up turns, and prompt UUIDs; ACP/Grok adds autonomous-turn lifecycle hooks (`_x.ai/*` background tasks, subagents, auto-wake turns, defaulting `GROK_AUTO_WAKE=false` when `DisableBackgroundTasks` is true and unset). Synced across `session.proto` (fields 22–24, 31–36), `NatsJsonContext`, `NatsLenientAgentEventSerializer`, `NatsSessionCreateRequest`, `NatsAgentClient` (`STARTUP_FAILED` → `AgentStartupException`), and `WorkerSessionRpcServer` (bounded live-delta forwarding and background slot tracking).
- **Startup & Cost Accounting Fixes:** Preserves candidate lookup paths for unrooted default CLI names, fails fast on explicit missing paths, prefers real Unix executables over `$HOME`-referencing shell shims, hardens Windows `PATHEXT`/`TEMP`, harvests early process exit codes and redacted stderr into `AgentStartupException`, un-shadows `WorkerMcpServer` server-level handlers in `DirectAgentClient`, consumes Claude `model_usage_since_last_result` (eliminating resume cost double-counting and recovering zeroed usage on `error_max_budget_usd`), baselines `duration_api_ms` on first resumed result, and throws `BudgetExceededException` when lifetime budget is exhausted.
