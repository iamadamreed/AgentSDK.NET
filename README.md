# AgentSDK.NET

[![CI](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/ci.yml/badge.svg)](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/ci.yml)
[![Publish to GitHub Packages](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/publish.yml/badge.svg)](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/publish.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4)](global.json)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-Compatible-success)](samples/AgentSdk.AotSmoke)

Modular `.NET 10 / .NET 11` (`net10.0;net11.0`, `IsAotCompatible=true`) primitives for multi-harness agent sessions (**Claude Code**, **Antigravity (`agy`)**, **Grok Build (`grok`)**) and distributed software factories, with **NATS** as an optional composable feature library.

> **Status:** All **11 Milestones (`M0–M9`)** and all **18 NuGet packages** are implemented and verified (`938` passing, `20` skipped, `0` failed across 7 `TUnit` suites × `net10.0;net11.0`; **`84.6%` line / `78.6%` branch** merged coverage; `18 .nupkg` + `18 .snupkg`; Linux, macOS, Windows, & NativeAOT CI green). See [docs/10-implementation-tracker.md](docs/10-implementation-tracker.md).

---

## Core Thesis

Most agent SDKs fail in one of two ways: either they wrap a raw terminal PTY and lose structured turn boundaries, usage accounting, and schema enforcement, or they chase every proprietary vendor `_meta` feature and collapse into brittle, single-vendor maintenance debt.

**AgentSDK.NET** takes the agnostic-parity middle ground:

- **Harnesses are lean execution engines.** Claude Code, Antigravity, and Grok Build are driven strictly for model intelligence, local tool execution, prompt caching, structured turn streaming, and core lifecycle primitives (`Warm`, `Sleep`, `Resume`, `Fork`, `Cancel`, MCP attach).
- **The SDK owns every higher-level capability.** Universal **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (`bitwarden`, `agentskills.io` catalogs), **MCP servers & gateway** (`postgres-mcp`, `github`), **Tooling** (`ToolCapability`, host toolchains), cross-model `send_message`, fabric subagents, human-in-the-loop gates, guarded Harel/XState-style statecharts, deterministic stage gates, work queues, and multi-host placement live in universal, model-agnostic primitives—so Claude, Antigravity, and Grok collaborate as equals across hosts with zero repo pollution.
- **NATS is a feature library, not a hard dependency.** Primitives 1–7 run 100% in-memory on a laptop with zero broker required. Adding `AgentSdk.Nats` and `AgentSdk.Worker` distributes the exact same sessions, capabilities, subagents, gates, statecharts, and queues across a multi-host fleet.

---

## Key Capabilities

- **Multi-Harness Agnostic Parity:** Switch providers via `AgentSessionOptions.ProviderOverride` (`AgentProviderId.Claude`, `AgentProviderId.Antigravity`, `AgentProviderId.Grok`) with normalized streaming `AgentEvent`s, structured JSON outputs, usage/cost accounting (`gen_ai.*` OpenTelemetry), and `CacheReadRatio`.
- **Cache-Preserving Lifecycle & `0 MB` Yield-and-Hibernate:** `Warm -> Sleep -> Resume -> Fork` terminates idle or parked CLI subprocesses (`0 MB` RAM while waiting on human review, CI, or subagents) and transparently wakes or branches from preserved prompt caches.
- **Zero-Pollution Universal Capabilities:** Author **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (`bitwarden`, `agentskills.io` catalogs, `.claude/agents/*.md`), **MCP servers**, and **Tool policies** once; materialize isolated per-session bundles outside the target repository working tree.
- **Multi-Account Quota Pools & Pre-Output Failover:** `IAccountCredentialStore`, `SingleFlightOAuthRefreshCoordinator`, `InMemoryAccountPool` per-account cooldowns, sticky fork affinity, and opt-in pre-output failover (`AllowPreOutputAccountFailover`, `AllowAccountSwitchOnResume`).
- **Process Containment, OS Kernel Sandboxing & Crash-Surviving Holders:** Win32 Job Objects, Linux cgroups v2 + `prlimit`, macOS `libproc`, `.NET 11` `KillOnParentExit`, `SandboxedProcessHost` (Linux `bwrap` + `seccomp-bpf` + egress proxy; macOS Seatbelt), and detached `HolderProcessHost` supervision with CRC32 frame journals and PID-reuse-safe reattachment across worker restarts.
- **Deterministic Stage Gates & Guarded Statecharts:** Pure Harel/XState-style `(State, Input) -> (State, Effects)` engine with static CI BFS `StatechartPathChecker`, composable `StageGate`s (`Command`, `DiffRatchet`, `ArtifactSchema` Draft 2020-12, adversarial `CrossModelReview`, `HumanApproval`), and two-tier `IAgentGovernor` budgets.
- **Optional NATS Distributed Fabric & Polyglot Protobuf v3 Interop:** Drop-in `AgentSdk.Nats` + `AgentSdk.Worker` distributes sessions, capability bundles, work queues (`p0/p1/p2`), and journals across Linux/macOS/Windows worker fleets, with optional `AgentSdk.Serialization.Protobuf` (`agentsdk.session.v1` & `agentsdk.effect.v1`) for non-.NET consumers.
- **Full NativeAOT & `Microsoft.Extensions.AI` Support:** `IsAotCompatible=true` and `JsonSerializerIsReflectionEnabledByDefault=false` across all 18 packages, plus one-line `IAgentClient.AsIChatClient(...)` adaptation.

---

## Supported Harnesses

| Harness | Driver Package | Wire Protocol | Lifecycle | Isolation Strategy | Multi-Account Auth | MCP Transport |
|---|---|---|---|---|---|---|
| **Claude Code** (`claude`) | `AgentSdk.Harness.Claude` | `stream-json` bidirectional NDJSON | `Warm`, `Sleep`, `Resume`, `Fork`, `Cancel` | `CLAUDE_CONFIG_DIR` + `--setting-sources` + background/telemetry opt-outs | `setup-token` FD/file & profile directories (`--allow-account-switch`) | Loopback Stateless Streamable HTTP `2026-07-28` + `McpGateway` SSE→HTTP bridge |
| **Antigravity** (`agy`) | `AgentSdk.Harness.Antigravity` | ACP v1 JSON-RPC 2.0 (`agy acp`) | `Warm`, `Sleep`, `Resume`, `Fork`, `Cancel` | Isolated `HOME` / `--app-data-dir` / `--gemini-dir` | API key / ADC / single-OAuth concurrency guard (`SupportsConcurrentOAuthAccounts = false`) | Loopback Stateless Streamable HTTP `2026-07-28` + `McpGateway` SSE→HTTP bridge |
| **Grok Build** (`grok`) | `AgentSdk.Harness.Grok` | ACP v1 JSON-RPC 2.0 (`grok agent stdio`) | `Warm`, `Sleep`, `Resume`, `Fork` (`_x.ai/session/fork`), `Cancel` | Isolated `HOME` + `GROK_HOME` + `--no-leader` | `GROK_HOME` slots & TOML-escaped `auth_provider_command` | Loopback Stateless Streamable HTTP `2026-07-28` + `McpGateway` SSE→HTTP bridge |

---

## Installation (GitHub Packages)

Packages are published to **GitHub Packages** (`https://nuget.pkg.github.com/iamadamreed/index.json`). Configure the source once with a GitHub personal access token that has `read:packages`:

```bash
dotnet nuget add source "https://nuget.pkg.github.com/iamadamreed/index.json" \
  --name github-agentsdk \
  --username "<your-github-username>" \
  --password "<your-github-pat>" \
  --store-password-in-clear-text
```

Common package combinations:

1. **Embedded Local Engine (Zero Broker):**
   ```bash
   dotnet add package AgentSdk.Abstractions --source github-agentsdk
   dotnet add package AgentSdk.Extensions.DependencyInjection --source github-agentsdk
   dotnet add package AgentSdk.Harness.Claude --source github-agentsdk
   dotnet add package AgentSdk.Harness.Antigravity --source github-agentsdk
   dotnet add package AgentSdk.Harness.Grok --source github-agentsdk
   # Optional:
   # dotnet add package AgentSdk.StageGates --source github-agentsdk
   # dotnet add package AgentSdk.Extensions.AI --source github-agentsdk
   ```

2. **Stateless Web / Chat Gateway (Zero CLI Binaries):**
   ```bash
   dotnet add package AgentSdk.Abstractions --source github-agentsdk
   dotnet add package AgentSdk.Extensions.DependencyInjection --source github-agentsdk
   dotnet add package AgentSdk.Mcp --source github-agentsdk
   dotnet add package AgentSdk.Nats --source github-agentsdk
   # Optional polyglot Protobuf v3 wire interop:
   # dotnet add package AgentSdk.Serialization.Protobuf --source github-agentsdk
   ```

3. **Distributed Worker Host Daemon:**
   ```bash
   dotnet add package AgentSdk.Worker --source github-agentsdk
   dotnet add package AgentSdk.Nats --source github-agentsdk
   dotnet add package AgentSdk.Extensions.DependencyInjection --source github-agentsdk
   dotnet add package AgentSdk.Harness.Claude --source github-agentsdk
   dotnet add package AgentSdk.Harness.Antigravity --source github-agentsdk
   dotnet add package AgentSdk.Harness.Grok --source github-agentsdk
   ```

---

## Quickstart

### 1. Local Multi-Harness Session, Sleep (`0 MB` RAM) & Fork (Zero NATS)

```csharp
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.AI;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

ServiceCollection services = new();
services.AddAgentSdk(options => options.IdleSleepTimeout = TimeSpan.FromMinutes(10));
services.AddHarnessDriver(sp => new ClaudeHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(sp => new AntigravityHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(sp => new GrokHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));

await using ServiceProvider provider = services.BuildServiceProvider();
IAgentClient client = provider.GetRequiredService<IAgentClient>();

await using IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
{
    WorkingDirectory = "/workspaces/my-repo",
    ProviderOverride = AgentProviderId.Claude,
});

await foreach (AgentEvent evt in session.StreamTurnAsync("Summarize the architecture and propose a test plan."))
{
    switch (evt)
    {
        case ContentDeltaEvent delta:
            Console.Write(delta.DeltaText);
            break;
        case TurnEvent turn:
            Console.WriteLine($"\n[turn {turn.Kind}]");
            break;
    }
}

// Terminate the CLI subprocess (0 MB idle RAM) while keeping durable resume state and cached prefix.
await session.SleepAsync();

// Fork from the asleep session onto an isolated branch working directory without losing prompt cache.
await using IAgentSession branch = await session.ForkAsync(new SessionForkOptions
{
    BranchName = "alt-approach",
    WorkingDirectory = "/workspaces/my-repo-alt",
});

// Optional Microsoft.Extensions.AI bridge:
IChatClient chat = client.AsIChatClient(
    workingDirectory: "/workspaces/my-repo",
    provider: AgentProviderId.Antigravity);
```

### 2. Author-Once Universal Capabilities (Zero Repo Pollution)

```csharp
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Extensions.DependencyInjection;

services.AddAgentSdk(options =>
{
    options.ConfigureCapabilities = registry =>
    {
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "dotnet-expert",
            DisplayName = ".NET Expert",
            Version = "1.0.0",
            Description = "Implements and verifies .NET 10/11 changes with NativeAOT compliance.",
            SystemPrompt = "You are a .NET engineering specialist. Make minimal, deterministic changes.",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            Skills = ["bitwarden"],
            Tools = new ToolPolicySpec
            {
                Allowed =
                [
                    ToolCapability.FileRead,
                    ToolCapability.FileSearch,
                    ToolCapability.FileWrite,
                    ToolCapability.ShellExec,
                ],
                AllowedShellPrefixes = ["dotnet ", "git status", "git diff"],
                DeniedShellPatterns = ["git push --force", "rm -rf"],
            },
            RequiredToolchains =
            [
                new ToolchainSpec("dotnet", ">=10.0.0"),
                new ToolchainSpec("git"),
            ],
        });
    };
});
```

Use `ClaudeMarkdownImporter` and `AgentSkillsDirectoryLoader` to ingest existing `.claude/agents/*.md` definitions and `agentskills.io` skill directories directly into the same `ICapabilityRegistry`.

### 3. Stateless Gateway + Distributed NATS Worker Fleet (+ Optional Protobuf v3)

**Stateless Gateway (Zero CLI Binaries):**

```csharp
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Serialization.Protobuf;

services.AddAgentSdk(options => options.RegisterLocalProcessHost = false);
services.AddSingleton<IAgentSerializer>(ProtobufAgentSerializer.Default); // optional proto3; defaults to System.Text.Json
services.AddAgentNats(options =>
{
    options.Url = "nats://nats-broker:4222";
    options.SubjectPrefix = "ag";
    options.UseNatsAgentClient = true; // IAgentClient now routes over NATS transparently
});
```

**Distributed Worker Host (`AgentSdk.Worker`):**

```csharp
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Worker;
using Microsoft.Extensions.DependencyInjection;

if (await HolderDaemon.TryRunFromArgsAsync(args))
{
    return 0;
}

services.AddAgentSdk();
services.AddHarnessDriver(sp => new ClaudeHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(sp => new AntigravityHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(sp => new GrokHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddAgentNats(options => options.Url = "nats://nats-broker:4222");
services.AddAgentWorker(options =>
{
    options.WorkerId = new WorkerId("linux-build-01");
    options.PlacementTags = ["linux", "dotnet-10"];
    options.EnableHolderSupervision = true;
});
```

---

## Concentric Modular Rings

```mermaid
flowchart TB
    subgraph Ring2["Ring 2 — Optional Feature Libraries (Distributed & Ops)"]
        Nats["AgentSdk.Nats\n(JetStream · KV · Object Store · WorkQueue)"]
        Worker["AgentSdk.Worker\n(Distributed Host Daemon · Drain · Placement)"]
        Proto["AgentSdk.Serialization.Protobuf\n(Protobuf v3 Wire Contracts · Polyglot Interop)"]
        ExtAi["AgentSdk.Extensions.AI\n(Optional IChatClient Bridge)"]
        ExtDi["AgentSdk.Extensions.DependencyInjection\n(AddAgentSdk · AddHarnessDriver)"]
        Testing["AgentSdk.Testing\n(Fakes · InMemoryHarnessDriver · Fault Injection)"]
    end

    subgraph Ring1["Ring 1 — Model-Agnostic Primitives (Zero NATS)"]
        Session["AgentSdk.Session\n(Actor · SessionFold · Warm/Sleep/Resume/Fork)"]
        Mcp["AgentSdk.Mcp\n(Worker HTTP MCP · McpGateway · 6 Tool Packs)"]
        Caps["AgentSdk.Capabilities\n(Universal Agents · Skills · MCP · Tooling)"]
        Gates["AgentSdk.StageGates\n(Build/Test/Diff · Cross-Model · Human Gates)"]
        Statechart["AgentSdk.Statechart\n(Pure Engine · Parallel/History · Path Checker)"]
        Queue["AgentSdk.WorkQueue\n(Affinity + Pool Lanes · Governor Contracts)"]
    end

    subgraph Ring0["Ring 0 — Execution Boundary (Zero NATS, Zero Workflows)"]
        Harness["AgentSdk.Harness.*\n(ACP Base · Antigravity · Grok · Claude)"]
        Process["AgentSdk.Hosting.Processes\n(Local/Holder/Sandbox ProcessHosts · JSON-RPC)"]
        Abs["AgentSdk.Abstractions\n(Contracts · Events · Value Objects · Errors)"]
    end

    Ring2 --> Ring1
    Ring1 --> Ring0
    Harness --> Process
    Process --> Abs
```

---

## The 8 Modular Primitives

| # | Primitive | Primary Package(s) | Single Responsibility | NATS Dependency |
|---|---|---|---|---|
| 1 | **Transport & Process** | `AgentSdk.Hosting.Processes` | Numbered NDJSON framing, JSON-RPC 2.0, clean-env child process hosting, containment, kernel sandboxing, crash-surviving holders, FD/file credential delivery, isolated git clones | None |
| 2 | **Harness** | `AgentSdk.Harness.Acp`, `.Antigravity`, `.Grok`, `.Claude` | Lean launch planning + wire translation (`Warm`, `Sleep`, `Resume`, `Fork`, `Cancel`, MCP attach, multi-account auth, telemetry opt-out) | None |
| 3 | **Session** | `AgentSdk.Session` | Single-writer actor, pure `SessionFold` reducer, Yield-and-Hibernate (`0 MB` parked RAM), prompt-cache preservation, account failover, `InMemorySessionStore` | None |
| 4 | **MCP Bus & Gateway** | `AgentSdk.Mcp` | Stateless Streamable HTTP MCP (`2026-07-28`) server (6 cross-model tool packs) + `McpGateway` proxy (auth injection, BCL `SseParser` SSE→HTTP bridge, SSRF checks, tool filters) | None |
| 5 | **Universal Capabilities** | `AgentSdk.Capabilities` | Author-once **Agents**, **Skills** (`agentskills.io`, `bitwarden`), **MCP specs**, and **Tooling** (`ToolCapability`, `WorkerToolchainProbe`) compiled into isolated per-session bundles | None |
| 6 | **Stage Gate** | `AgentSdk.StageGates` | Deterministic build/test/diff/ratchet/schema gates, adversarial cross-model reviews, risk-triggered human gates, circuit-broken retries | None |
| 7 | **Statechart** | `AgentSdk.Statechart` | Pure `(State, Input) -> (State, Effects)` hierarchical/parallel/history engine with guarded model decisions, child DAGs, and CI BFS path checker | None |
| 8 | **Work Queue & NATS** | `AgentSdk.WorkQueue` (contracts) + `AgentSdk.Nats`, `AgentSdk.Worker` (feature) | Affinity & capability pool routing, `p0/p1/p2` anti-deadlock lanes, `<5m` fork cache scheduling, `10s AckProgress` leases, JetStream journals, KV registries, Object Store artifacts, Governor | `NATS.Net 2.7+` (feature library only) |

---

## Complete 18-Package Catalog

All 18 libraries target `net10.0;net11.0`, enable `IsAotCompatible=true`, `JsonSerializerIsReflectionEnabledByDefault=false`, `EnablePackageValidation=true`, and ship portable `.snupkg` symbols plus XML documentation. **9 of the 18 packages have zero external NuGet dependencies.**

| Ring | Package | External NuGet Dependencies | Responsibility |
|---|---|---|---|
| **Ring 0** | `AgentSdk.Abstractions` | *None* | Validated IDs, errors, polymorphic `AgentEvent`, accounts, resilience contracts, `gen_ai.*` tags, `AgentSdkJsonContext` |
| **Ring 0** | `AgentSdk.Hosting.Processes` | `Microsoft.Extensions.Logging.Abstractions` | `Utf8LinePipeReader`, `JsonRpcConnection`, `LocalProcessHost`, `HolderProcessHost`, `SandboxedProcessHost`, `SafeGitWorkspaceCloner` |
| **Ring 0** | `AgentSdk.Harness.Acp` | *None* | Shared non-blocking ACP v1 driver & JSON-RPC connection base |
| **Ring 0** | `AgentSdk.Harness.Antigravity` | *None* | `agy acp` driver (`HOME`-relative isolation, HTTP-only MCP, `_meta.antigravity.*`, CLI auth/quota probes) |
| **Ring 0** | `AgentSdk.Harness.Grok` | *None* | `grok agent stdio` driver (`HOME`+`GROK_HOME` isolation, `--no-leader`, `_x.ai/session/fork`, CLI auth/quota probes) |
| **Ring 0** | `AgentSdk.Harness.Claude` | *None* | `stream-json` driver (`CLAUDE_CONFIG_DIR`, `setup-token` FD/file auth, background-task & telemetry opt-outs) |
| **Ring 1** | `AgentSdk.Capabilities` | `Microsoft.Extensions.FileSystemGlobbing`, `Semver`, `VYaml` | `AgentPackage`, `SkillPackage`, `CanonicalMcpServer`, `ToolPolicyCompiler`, `WorkerToolchainProbe`, `ClaudeMarkdownImporter`, `BundleMaterializer` |
| **Ring 1** | `AgentSdk.Mcp` | `ModelContextProtocol.AspNetCore` | Loopback stateless Streamable HTTP MCP (`2026-07-28`), 6 tool packs, `McpGateway` (BCL `SseParser`, auth injection, SSRF defense) |
| **Ring 1** | `AgentSdk.Session` | *None* | `SessionFold`, `CompiledToolPermissionPolicy`, `InMemorySessionStore`, `InMemoryArtifactStore`, `InMemoryAccountPool`, `SessionRuntime`, `DirectAgentClient` |
| **Ring 1** | `AgentSdk.StageGates` | `Corvus.Text.Json.Validator` | `CommandStageGate`, `DiffRatchetStageGate`, `HumanApprovalStageGate`, `ArtifactSchemaStageGate` (Draft 2020-12), `CrossModelReviewStageGate` |
| **Ring 1** | `AgentSdk.Statechart` | *None* | Pure Harel/XState engine, fluent DSL, JSON IR, Mermaid export, static BFS `StatechartPathChecker` |
| **Ring 1** | `AgentSdk.WorkQueue` | *None* | `AgentGovernor`, `RunTreeCoordinator`, `InMemoryWorkQueue` (`p0/p1/p2`, `<5m` fork priority, `AckWait`/`AckProgress`, quota backoff, DLQ) |
| **Ring 2** | `AgentSdk.Extensions.AI` | `Microsoft.Extensions.AI.Abstractions` | Optional `IChatClient` adapter (`IAgentClient.AsIChatClient(...)`) |
| **Ring 2** | `AgentSdk.Extensions.DependencyInjection` | `Microsoft.Extensions.DependencyInjection.Abstractions` | `AddAgentSdk()` and `AddHarnessDriver()` DI registration helpers |
| **Ring 2** | `AgentSdk.Testing` | *None* | `FakeAgentClient`, `InMemoryHarnessDriver`, `InMemoryHarnessConnection`, `FaultInjectingProcessHost`, `SessionTestFixtures` |
| **Ring 2** | `AgentSdk.Nats` | `NATS.Net`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Logging.Abstractions` | JetStream/KV/ObjectStore fabric, `SubjectRegistry`, CAS `NatsSessionJournal`, per-lane `NatsWorkQueue`, `10s AckProgress`, W3C `traceparent`/`baggage`, `NatsAgentClient`, `AddAgentNats()` |
| **Ring 2** | `AgentSdk.Worker` | `Microsoft.Extensions.Hosting.Abstractions` | `AgentWorkerService` daemon, `OnDemandBundleArchiveCache` (SHA-256 + zip-slip safe), `WorkerSessionRpcServer`, `AddAgentWorker()` |
| **Ring 2** | `AgentSdk.Serialization.Protobuf` | `Google.Protobuf` | Optional zero-reflection Protobuf v3 wire interop (`ProtobufAgentSerializer`, `agentsdk.session.v1` & `agentsdk.effect.v1`, packed `.proto` schemas under `protos/`) |

---

## Security, Containment & Operational Resilience

| Defense Layer | Mechanism |
|---|---|
| **Process-Tree Containment & Watchdogs** | `LocalProcessHost` enforces Win32 Job Objects + NTFS `.secrets` DACLs, Linux cgroups v2 + `prlimit` + `/proc` descendant sweep, macOS `libproc` `proc_pid_rusage`, `.NET 11` `KillOnParentExit`, 4-tier `TimeProvider` watchdogs, `SlidingWindowCrashLoopBreaker`, and `HostAdmissionController`. |
| **OS Kernel Sandboxing** | `SandboxedProcessHost` decorator (fail-closed): Linux `bwrap` (read-only `.git`, AppArmor userns preflight) + `seccomp-bpf` (`x86_64`/`aarch64`) + `HttpConnectAllowlistProxy`; macOS deny-default Seatbelt SBPL (APFS case-insensitive `.git` & credential denials). |
| **Crash-Surviving Holders** | `HolderProcessHost` delegates child execution to a detached `HolderDaemon` with IEEE CRC32 frame journals (`ftruncate` torn-write recovery), peer-authenticated UDS (`0600`) / `CurrentUserOnly` Named Pipes, dead-man parent leases that zero `.secrets`, and PID-reuse-safe reattachment. |
| **Credential & Workspace Hygiene** | Unix FD-pipe / restricted-ACL credential delivery, redacted `AccountAuthMaterial.ToString()`, default `.git/**`/`.claude/**`/`.gemini/**`/`.vscode/**` write protection, symlink/TOCTOU refusal, `SecretRedactor`, and `SafeGitWorkspaceCloner`. |
| **Scoped MCP Bus & SSRF Defense** | Ephemeral 256-bit per-session capability routes (`/mcp/{token}`), in-memory `ICredentialResolver` header injection (external tokens never leave the gateway), and `McpGateway` DNS-rebinding / IMDS / RFC-1918 / ULA SSRF blocking on `ConnectCallback`. |
| **Deterministic Stage Gates** | `CommandStageGate`, `DiffRatchetStageGate`, `ArtifactSchemaStageGate` (Draft 2020-12 via `Corvus.Text.Json.Validator`), adversarial `CrossModelReviewStageGate` (`reviewer != builder`), and risk-triggered `HumanApprovalStageGate`. |

---

## Samples, Reference Templates & Observability

| Path | Description | Quick Command |
|---|---|---|
| [`samples/AgentSdk.Sample.Cli`](samples/AgentSdk.Sample.Cli) | Broker-free local sample: DI wiring, 3 drivers, statechart path check, toolchain probe, and zero-pollution scratch bundle materialization | `dotnet run --project samples/AgentSdk.Sample.Cli -f net11.0` |
| [`samples/AgentSdk.Worker.Host`](samples/AgentSdk.Worker.Host) | Standalone distributed worker daemon pairing `AgentSdk.Worker`, `AgentSdk.Nats`, `HolderDaemon`, and all 3 harness drivers | `dotnet run --project samples/AgentSdk.Worker.Host -f net11.0 -- --dry-run` |
| [`samples/AgentSdk.AotSmoke`](samples/AgentSdk.AotSmoke) | End-to-end NativeAOT smoke suite covering core, resilience, multi-account, holder/sandbox, NATS wire JSON, OSS/BCL, and Protobuf v3 | `dotnet publish samples/AgentSdk.AotSmoke -c Release -f net11.0 -p:PublishAot=true` |
| [`benchmarks/AgentSdk.Benchmarks`](benchmarks/AgentSdk.Benchmarks) | `BenchmarkDotNet` microbenchmarks for framing, `SessionFold`, and `StatechartPathChecker` | `dotnet run --project benchmarks/AgentSdk.Benchmarks -c Release` |
| [`templates/chat-gateway-mcp-bridge`](templates/chat-gateway-mcp-bridge/README.md) | Pattern 2 blueprint: stateless NATS gateway + scoped HTTP MCP bridge holding chat/ticket tokens strictly in memory | Copy into your host project |
| [`templates/issue-to-pr-factory`](templates/issue-to-pr-factory/README.md) | Pattern 3 blueprint: event-driven issue-to-PR factory with 4 universal agents (`planner-agent`, `dotnet-expert`, `pr-reviewer`, `security-auditor`) and `plan.schema.json` | Copy into your host project |
| [`deploy/observability`](deploy/observability/README.md) | OpenTelemetry `gen_ai.*` & `process.*` collector config, 7 Prometheus alert rules, and 13-panel Grafana worker-fleet dashboard | See `deploy/observability/README.md` |

---

## Building, Testing & Verification

```bash
# Build all 18 libraries, samples, and 7 test suites (net10.0;net11.0, warnings-as-errors)
dotnet build AgentSDK.slnx -c Release

# Run the full TUnit suite on Microsoft.Testing.Platform (requires nats-server or Docker for NATS tests)
dotnet test --solution AgentSDK.slnx -c Release --no-build

# Pack and verify all 18 .nupkg + 18 .snupkg packages (contents, symbols, XML docs, packed .proto schemas)
rm -rf artifacts/package/release
dotnet pack AgentSDK.slnx -c Release --no-build
./scripts/verify-packages.sh artifacts/package/release

# Publish and run the NativeAOT smoke test
dotnet publish samples/AgentSdk.AotSmoke/AgentSdk.AotSmoke.csproj -c Release -f net11.0 -p:PublishAot=true -p:TreatWarningsAsErrors=true -o artifacts/aot-smoke
./artifacts/aot-smoke/AgentSdk.AotSmoke

# Run OSS hygiene, markdown link checking, secret scan, and pinned skills verification
./scripts/verify-oss-hygiene.sh
python3 eng/scripts/verify-skills-lock.py
dotnet format whitespace AgentSDK.slnx --verify-no-changes --no-restore
```

Opt-in live CLI smoke tests (disabled by default; target the cheapest model on each subscription harness):

```bash
AGENTSDK_RUN_LIVE_AUTH_PROBES=1 dotnet test --project tests/AgentSdk.LiveProbes.Tests -f net11.0
AGENTSDK_RUN_LIVE_HARNESS_SMOKE=1 dotnet test --project tests/AgentSdk.LiveProbes.Tests -f net11.0
```

---

## Documentation Index

- [CLAUDE.md](CLAUDE.md) — Standing engineering rules, OSS purity policy, modular boundaries, universal capability parity, cache/RAM discipline, and CLI probe hygiene.
- [docs/01-charter-and-first-principles.md](docs/01-charter-and-first-principles.md) — Mission, agnostic parity spectrum, `.NET 10 / .NET 11` runtime rationale, verified CLI/SDK ground truth (`[CONFIRMED]`), resolved Milestone 0 probes (`P-01`–`P-05`), and explicit non-goals.
- [docs/02-architecture-and-layers.md](docs/02-architecture-and-layers.md) — Solution topology (`AgentSDK.slnx`), dependency matrix enforced by `ArchitectureTests`, value objects, exception hierarchy, and top-level `IAgentClient`/`IAgentSession` contracts.
- [docs/03-harness-and-session-engine.md](docs/03-harness-and-session-engine.md) — Minimal `IHarnessDriver`/`IHarnessConnection` contracts, safe workspace cloning, `MaterializedBundle` + runtime permission callback, shared ACP v1 reuse, `Warm -> Sleep -> Resume -> Fork` lifecycle, prompt-cache preservation invariants, `AgentEvent` hierarchy, and `SessionFold` actor design.
- [docs/04-universal-agents-skills-mcp-and-tooling.md](docs/04-universal-agents-skills-mcp-and-tooling.md) — Universal **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (`bitwarden` CLI case study & `agentskills.io` portability), **MCP** (`CanonicalMcpServer` + `McpGateway`), and **Tooling** (`ToolCapability`, double enforcement, `WorkerToolchainProbe`) across all 3 harnesses.
- [docs/05-worker-mcp-collaboration-bus.md](docs/05-worker-mcp-collaboration-bus.md) — Embedded stateless Streamable HTTP (`2026-07-28`) Worker MCP server, `McpGateway` loopback routing, all 6 built-in cross-model tool packs, and Yield-and-Hibernate execution flow.
- [docs/06-orchestration-gates-and-queues.md](docs/06-orchestration-gates-and-queues.md) — Two-tier subagent governance (`IAgentGovernor`), two-level Harel/XState-style orchestration and static BFS Path Checker, composable `StageGate` pipeline, and anti-deadlock affinity/pool `WorkQueue` with `<5m` fork scheduling.
- [docs/07-nats-distributed-feature.md](docs/07-nats-distributed-feature.md) — How `AgentSdk.Nats` plugs into Rings 0–1, complete subject/stream/KV/Object Store topology, strict limit validation, `10s AckProgress` leases, advisory DLQ handling, W3C `baggage` tracing, pluggable `IAgentSerializer`, Operator Mode profiles, and leaf nodes.
- [docs/08-integration-patterns-and-roadmap.md](docs/08-integration-patterns-and-roadmap.md) — Three canonical OSS integration patterns and M0–M9 implementation & verification roadmap.
- [docs/09-dev-tooling-skills-and-best-practices.md](docs/09-dev-tooling-skills-and-best-practices.md) — Official `.NET` team Agent Skills, `.slnx`/`global.json`/CPM/AOT/SourceLink packaging, 4-plane Roslyn & `ArchUnitNET` gates, `System.IO.Pipelines` & `Channel<T>` runtime patterns, `TUnit` + `FakeTimeProvider` testing, `gen_ai.*` OTel, and publishing conventions.
- [docs/10-implementation-tracker.md](docs/10-implementation-tracker.md) — Live milestone, epic, issue, package maturity, and test-baseline tracker synced with GitHub Issues.
- [docs/adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md](docs/adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md) — Upstream OSS SDK readiness evaluation (`XState`, `StreamJsonRpc`, ACP, Anthropic, `CliWrap`) and keep-vs-adopt ADR.
- [templates/README.md](templates/README.md) — Reference workflow templates (`chat-gateway-mcp-bridge` and `issue-to-pr-factory`).
- [deploy/observability/README.md](deploy/observability/README.md) — OpenTelemetry `gen_ai.*` & `process.*` collector config, Prometheus alert rules, and Grafana worker-fleet dashboard.
- [CONTRIBUTING.md](CONTRIBUTING.md) — Architecture rules, local setup, 5-axis label taxonomy, `MinVer` release tag conventions, and PR workflow.
- [SECURITY.md](SECURITY.md) — Vulnerability reporting policy and defense-in-depth process/credential isolation boundaries.
- [LICENSE](LICENSE) — MIT License.
