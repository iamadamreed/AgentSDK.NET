# 08 · Integration Patterns & Implementation Roadmap

This document shows the canonical ways open-source adopters integrate **AgentSDK.NET** — from a zero-broker local CLI to a symmetric multi-host peer mesh and event-driven software factory — followed by the **M0–M12** implementation and verification roadmap.

---

## 1. Three Canonical Integration Patterns

### Pattern 1 · Embedded Local Engine (`DirectAgentClient` — Zero NATS)

Ideal for CLI utilities, desktop applications, CI steps, and fast deterministic unit/integration tests.

- Uses Ring 0 (`Hosting.Processes` + `Harness.*`) and Ring 1 (`Capabilities` + `Mcp` + `Session` + optional `StageGates`/`BehaviorTree`).
- Zero broker, zero external daemon, zero network dependencies beyond model API inference.
- Switch between **Claude Code**, **Antigravity (`agy`)**, and **Grok Build (`grok`)** via a single `Provider` field on `AgentSessionOptions` / `AgentRunRequest`.

---

### Pattern 2 · Symmetric Peer Mesh or Split Gateway + Worker Fleet (`NatsAgentClient` + `AgentSdk.Worker`)

**Host modularity is capable, not required.** By default, every peer host in a multi-node fleet can stay **symmetric** — registering `AddAgentSdk()`, local harness drivers, `AddAgentNats()`, and `AddAgentWorker()` so any node can both submit/orchestrate runs and execute local or remote turns. When a deployment wants strict perimeter isolation (e.g., separating public web/chat traffic from build machines), the exact same packages allow stripping a node down to a **CLI-free stateless gateway** or a **headless worker**:

| Single-Host Anti-Pattern | Distributed Pattern with AgentSDK.NET |
|---|---|
| Web/chat API container embeds CLI binaries and spawns subprocesses locally | Host application becomes a **stateless NATS gateway** (`NatsAgentClient`) with zero CLI binaries in its image; `AgentSdk.Worker.Host` scales across Linux build VMs, GPU nodes, and macOS workers. |
| Locked to one CLI/provider | Per-agent / per-stage multi-harness routing across **Claude Code**, **Antigravity**, and **Grok Build** with cross-provider fallback chains. |
| Skills & agent prompts baked into container images | Published as versioned manifests (`<P>_CAPABILITIES` KV) and SHA-256 archives (`<P>_ARTIFACTS` Object Store), materialized cleanly per session with zero repo pollution. |
| In-memory session dictionaries & volatile sequence numbers | Durable JetStream journal `<P>_EVENTS` (`<p>.ev.<sid>`) + `<P>_SESSIONS` KV; gateway restarts lose zero events or sequence continuity. |
| Global rate-limit flag trips all users/agents at once | Per-provider, per-account `QuotaObservedEvent` in `<P>_META`; workers pause pulling exhausted accounts and route to healthy accounts or fallback providers. |
| Permissive defaults + prose prompt rules | Code-enforced `ToolPolicySpec` (launch pruning + runtime `can_use_tool` / `session/request_permission` callbacks) + deterministic `StageGate`s. |
| Chat/API bot tokens placed inside agent subprocess environments | Gateway exposes chat/ticket tools as a scoped HTTP MCP bridge; remote workers call back through `McpGateway` without ever holding external bot tokens. |

```mermaid
flowchart LR
    subgraph Inbound["User & System Triggers"]
        Chat["Chat (Slack / Mattermost / Discord)"]
        Web["Web UI (SSE / WebSocket)"]
        VCS["GitHub / GitLab Webhooks"]
    end

    subgraph Assets["Universal Capability Sources"]
        SkillsRepo["agentskills.io Catalog\n+ .claude/agents/* + bitwarden"]
        AppCfg["App Config / DB Registry"]
    end

    subgraph Gateway["Host Application Gateway (Stateless)"]
        Client["NatsAgentClient"]
        Bridge["Scoped HTTP MCP Bridge\n(Holds Chat / API Tokens)"]
    end

    subgraph Fabric["NATS Cluster (Optional Feature Library)"]
        JS["JetStream Streams · KV (CAPABILITIES/WORKERS)\nObject Store (ARTIFACTS) · Governor"]
    end

    subgraph Fleet["Distributed AgentSdk.Worker Pool"]
        W1["Linux Worker 1 (Claude + Grok · dotnet-10)"]
        W2["Linux Worker 2 (Antigravity + Claude · dotnet-10)"]
        W3["GPU / Internal LAN Worker"]
        W4["macOS Edge Leaf (Swift / Xcode)"]
    end

    SkillsRepo & AppCfg -->|Publish Manifests + Archives| JS
    Chat & Web & VCS --> Client --> JS
    JS <--> W1 & W2 & W3 & W4
    W1 & W2 & W3 & W4 -.->|Scoped MCP Callback| Bridge --> Chat
```

#### Strangler-Fig Migration Checklist
1. Install `AgentSdk.Abstractions`, `AgentSdk.Capabilities`, `AgentSdk.Nats`, and `AgentSdk.Extensions.DependencyInjection` in the host gateway.
2. Ingest existing markdown agents/skills (`ClaudeMarkdownImporter`, `AgentSkillsDirectoryLoader`) and publish archives to `<P>_ARTIFACTS` + manifests to `<P>_CAPABILITIES`.
3. Map application agent rows into `AgentPackage` definitions via `ManifestPackageLoader` (or a small host adapter).
4. Deploy `AgentSdk.Worker.Host` nodes with pinned CLIs, `WorkerToolchainProbe`, and local read-only git object mirrors.
5. Route traffic behind a per-agent feature flag (starting with read-only reviewers/reporters, then interactive bots, then unattended workflows) and retire legacy in-process CLI spawning once all agents run on workers.

> **Reference Template:** See [`templates/chat-gateway-mcp-bridge`](../templates/chat-gateway-mcp-bridge/README.md) for a ready-to-adapt Pattern 2 gateway and scoped HTTP MCP bridge blueprint.

---

### Pattern 3 · Event-Driven Issue-to-PR Software Factory

Composes all 8 primitives into an automated, human-governed engineering pipeline triggered by bug reports, triage investigations, or repository issues:

```mermaid
flowchart LR
    Intake["1. Intake / Investigation\n(Structured Report + Issue)"] --> Plan["2. Plan Stage\n(Verify Repro & Scope)"]
    Plan --> PlanGate{"3. Plan / Risk Gate\n(Auto or Human Approve)"}
    PlanGate --> Impl["4. Implement Stage\n(dotnet-expert on Build Worker)"]
    Impl --> Verify{"5. Verify Gate\n(Build / Test / Diff Ratchet)"}
    Verify -->|Fail + Findings| Impl
    Verify -->|Pass| Review{"6. Cross-Model Review\n(pr-reviewer != builder\n+ security-auditor)"}
    Review -->|Changes Requested| Impl
    Review -->|Approved| Ship["7. Open Linked PR\n(+ CI Wake Loop)"]
```

- **Human safety gates:** Configurable per workflow/repo (`AlwaysAsk`, `AskOnRiskTrigger`, `UndoWindow`, or `AutoApprove` for Draft PRs).
- **Cache-efficient loops:** Verification findings wake the **same** builder session (`Warm` or `Resume`), while `pr-reviewer` and `security-auditor` run in fresh read-only sessions on a **different provider** handed only `BRIEF.md`, `PLAN.md`, and `git diff`.
- **Zero idle RAM:** Every wait on human review, CI completion, or parallel subagent fan-out parks via Yield-and-Hibernate (`0 MB RAM`).

> **Reference Template:** See [`templates/issue-to-pr-factory`](../templates/issue-to-pr-factory/README.md) for a ready-to-adapt Pattern 3 issue-to-PR software factory blueprint.

---

## 2. Phased Implementation & Verification Roadmap (`M0`–`M12`)

Verified baseline at **M12 (All M0–M12 Milestones Closed)**: **18 NuGet packages** (`18 .nupkg` + `18 .snupkg`) with **3 bundled Roslyn source generators** (`AgentSdk.Identifiers.SourceGenerator`, `AgentSdk.Mcp.SourceGenerator`, `AgentSdk.BehaviorTree.SourceGenerator`), **`1,464` passing / `22` skipped / `0` failed (`1,486` total)** across 7 `TUnit` suites × `net10.0;net11.0`, **`84.6%` line / `78.6%` branch** merged hand-written coverage baseline (`eng/coverage.settings.xml`), `AgentSdk.Benchmarks`, and `AgentSdk.AotSmoke` (including `[StronglyTypedId]`, `[GeneratedMcpToolPack]`, guarded `[GeneratedBehaviorTree]`, M5 containment/resilience, M5.5 multi-account, M6 holder/sandbox, M7 NATS/wire JSON, M8 OSS/BCL, M9 Protobuf v3, M11 NATS MCP/micro, and M12 Auth Callout/UndoWindow/topology checks).

### M0–M6 · Closed Foundation (`#1`–`#5`, `#8`, `#10`, `#11`)
- **M0 · Live Protocol & Universal Bundle Probes (`#1`, `[CONFIRMED]` 2026-12-23):** Executed scratch-isolated probes against `claude 2.1.357`, `agy 1.6.3`, and `grok 1.0.116`, resolving `P-01`–`P-05` (see [01-charter-and-first-principles.md](01-charter-and-first-principles.md)) and committing 7 scrubbed golden fixtures under `tests/AgentSdk.Harness.Tests/Fixtures/`.
- **M1 · Solution Scaffold, Abstractions, Hosting, Capabilities, MCP & Session (`#2`):** `AgentSDK.slnx` (`net10.0;net11.0`, CPM, `TreatWarningsAsErrors`, `IsAotCompatible`), `AgentSdk.Abstractions`, `AgentSdk.Hosting.Processes`, `AgentSdk.Capabilities`, `AgentSdk.Mcp`, `AgentSdk.Session`, and `ArchitectureTests`.
- **M2 · All Three Lean Harnesses & Cross-Provider Parity Suite (`#3`):** `AgentSdk.Harness.Acp`, `AgentSdk.Harness.Antigravity`, `AgentSdk.Harness.Grok`, `AgentSdk.Harness.Claude`, shared `HarnessConformanceSuite<TDriver>`, and opt-in `AgentSdk.LiveProbes.Tests`.
- **M3 · Stage Gates, Behavior Tree, Work Queue & Governor (`#4`):** In-memory `AgentSdk.StageGates`, `AgentSdk.BehaviorTree` (composites, JSON genome, taint/gate verifier, blueprint renderer, bundled Roslyn source generator — superseding `AgentSdk.Statechart`, see [ADR 0002](adr/0002-behavior-tree-composites-and-source-generation.md)), `AgentSdk.WorkQueue`, plus `AgentSdk.Extensions.AI`, `AgentSdk.Extensions.DependencyInjection`, `AgentSdk.Testing`, and GitHub Actions CI/CD.
- **M4 · Verification, Live Harness Parity & Benchmarks (`#5`, Epic `#46`):** Antigravity `session/set_config_option` & Grok `--reasoning-effort` (`#39`), guarded cheapest-model live C# smoke suite (`#40`), `BenchmarkDotNet` hot-path benchmarks + importer/DI fixes (`#33`), `Stryker.NET 5.2.0` mutation closure (`+11.2 pp` to `+31.0 pp` across 5 targets + 2 real bug fixes, `#41`), and Windows CI + Linux NativeAOT smoke gate (`#42`).

- **M5 · Process Control, Resource Governance, Resilience & Safety (`#10`, Epic `#53`, Closed):**
  - `#49` — Cross-platform process-tree containment (Win32 Job Objects + NTFS `.secrets` DACLs, Linux cgroups v2 + `prlimit` + `/proc` descendant sweep, macOS `libproc` `proc_pid_rusage` + descendant sweep), `KillOnParentExit` (Linux/Windows `.NET 11`), real Unix `CredentialDeliveryMode.FileDescriptor` anonymous pipes, signal escalation, and exit classification fixes.
  - `#50` — Bounded pipe/actor backpressure, priority control channel, 4-tier `TimeProvider` watchdogs, zero-dep `SlidingWindowCrashLoopBreaker`, `InMemoryWorkQueue` depth/lease-cap/backoff/reaper hardening, and `HostAdmissionController`.
  - `#51` — Default `.git/**`/`.claude/**`/`.gemini/**`/`.vscode/**` protection, symlink/TOCTOU & APFS case-insensitivity checks, untrusted-git hardening, `McpGateway` DNS-rebinding & IMDS SSRF `ConnectCallback`, `SkillFileEntry` SHA-256 verification, stage-gate caps, and `SecretRedactor`.
  - `#52` — Zero-dep OTel `process.*` & circuit-breaker diagnostics and cross-platform fault/security test suites (`+73` tests across `net10.0;net11.0`).
- **M5.5 · Multi-Account Credentials, Quota Pools & Failover (`#11`, Epic `#58`, Closed):**
  - `#54` — Ring 0 `Abstractions.Accounts` contracts (`IAccountCredentialStore`, `IOAuthRefreshCoordinator`, `IAccountPool`, `IAccountAuthProbe`, `IQuotaProbe`), redacted `AccountAuthMaterial.ToString()`, bounded-cardinality OTel account counters, `[method: JsonConstructor]` on all 6 identifier structs, and `LocalProcessHost` `EnvironmentValue` / `_FILE_DESCRIPTOR` fallback fix.
  - `#55` — `InMemoryAccountCredentialStore` (collision-safe CAS), `EnvironmentAccountCredentialStore`, `DirectoryProfileAccountStore` (reparse-safe atomic write-back), `CompositeAccountCredentialStore`, `SingleFlightOAuthRefreshCoordinator` (fail-closed `OutcomeUnknown`), and harness driver auth wiring across Claude (`setup-token` FD/file, canonicalized `CLAUDE_CONFIG_DIR`, env scrubbing, `--allow-account-switch`), Antigravity (`SupportsConcurrentOAuthAccounts = false`, explicit `--app-data-dir`/`--gemini-dir`, API key / ADC / profile), and Grok (`GROK_HOME` + `--no-leader`, `auth_provider_command` TOML escaping).
  - `#56` — `InMemoryAccountPool` (decoupled quota snapshot vs absolute UTC cooldowns, identity-cursor round-robin, in-flight launch reservations), CLI probes (`ClaudeAuthStatusProbe`, `AntigravityUsageQuotaProbe`, `GrokUsageQuotaProbe`), `SessionRuntime` sticky fork fix (`_activeAccountId`) + opt-in pre-output boundary failover + resume cooldown switch, and `AddAgentSdk` DI wiring.
  - `#57` — `MultiAccountCredentialAndDriverTests`, `AccountPoolAndFailoverTests`, `MultiAccountDiTests`, extended `AgentSdk.AotSmoke`, and architecture specs (`docs/03`, `docs/06`, `docs/07`).

- **M6 · OS Kernel Sandboxing & Crash-Surviving Holders (`#8`, Epic `#48`, Closed):**
  - `#23` — `HolderProcessHost : IReattachableProcessHost`, `HolderProcessHandle : ISupervisedProcessHandle`, `HolderFrameJournal` (IEEE CRC32 + `ftruncate` torn-write recovery), `ProcessIdentityInspector` (Linux `PR_SET_CHILD_SUBREAPER` + `pidfd_open`, macOS `proc_pidinfo`, Windows `GetProcessTimes`), single-user peer-authenticated UDS (`0600`, `sun_path < 100B`) & `CurrentUserOnly` Named Pipe IPC, dead-man parent lease TTL (`LeaseExpired` + `.secrets` zeroing), `HolderDaemon` wired into `AgentSdk.Worker.Host`, and `SessionFold`/`SessionRuntime`/`DirectAgentClient` reattach wiring.
  - `#43` — `SandboxedProcessHost` decorator (fail-closed), `LinuxBwrapSandboxBuilder` (AppArmor `kernel.apparmor_restrict_unprivileged_userns` preflight, read-only `.git`), `LinuxSeccompBpfBuilder` (`x86_64` + `aarch64` classic BPF), `MacOsSeatbeltProfileBuilder` (deny-default SBPL, APFS case-insensitive `.git` regex, credential denials), and `HttpConnectAllowlistProxy` (DNS-rebinding/IMDS/RFC-1918/ULA SSRF blocking).
  - `#44` — `SandboxAdversarialTests` (incl. live macOS Seatbelt & Linux `bwrap` checks, SSRF proxy, resource bombs), `HolderCrashRecoveryTests` (torn-write/CRC32, PID-reuse, detach/reattach replay, lease expiry, orphan reaping, detached `AgentSdk.Worker.Host` survival), and `SessionReattachTests`.

### M7 · NATS Distributed Fabric & Worker Fleet (Milestone 6, Epic `#29`, Closed)
- `#18`–`#21` — Implemented `AgentSdk.Nats` (`IAgentSerializer` + `SystemTextJsonAgentSerializer`, fail-closed fabric specs, `SubjectRegistry`, CAS `NatsSessionJournal` + lost-ack recovery, KV/ObjectStore registries, per-lane `fx_workers_p0/p1/p2` `NatsWorkQueue` with `<P>_META` lease-attempt tracking, `10s AckProgress` timer loop, `MAX_DELIVERIES` advisory DLQ, W3C `traceparent` + `baggage` propagation, `NatsAgentClient`, `AddAgentNats`), `AgentSdk.Worker` (`OnDemandBundleArchiveCache`, `WorkerSessionRpcServer`, `AgentWorkerService`, `AddAgentWorker`), `samples/AgentSdk.Worker.Host` (`--dry-run` + `HolderDaemon`), and `tests/AgentSdk.Nats.Tests` (`28/28` × 2 TFMs against ephemeral `nats-server -js` and `Testcontainers.Nats`).

### M8 · Official OSS SDK Adoption (Milestone 7, Epic `#47`, Closed)
- `#32`, `#34`–`#37` — Migrated `WorkerMcpServer` onto `ModelContextProtocol.AspNetCore 2.5.0` (verified end-to-end with `McpClient`), `McpGateway` onto BCL `System.Net.ServerSentEvents.SseParser`, `ArtifactSchemaStageGate` onto `Corvus.Text.Json.Validator 5.8.15` (collision-free AOT-safe `JsonSchemaEvaluator.Compile`), `CrossModelReviewStageGate` onto BCL `JsonSchemaExporter`, diff parsing onto shared streaming `UnifiedDiffScanner`, `ClaudeMarkdownImporter` onto `VYaml 1.6.2` (quoted-comma fix + shared `YamlScalarFormatter`), `SemVerRangeMatcher` onto `Semver 3.0.0`, and unified `PathGlobMatcher` onto `Microsoft.Extensions.FileSystemGlobbing 11.0.1` (removed unused `ModelContextProtocol.Extensions.Skills`).

### M9 · Polyglot Interop, Templates & Ecosystem (Milestone 9, Epic `#30`, Closed)
- `#22` — Optional `AgentSdk.Serialization.Protobuf` (`ProtobufAgentSerializer`, `application/x-protobuf`) implementing `IAgentSerializer` for `agentsdk.session.v1` and `agentsdk.effect.v1` proto3 wire interop, with `.proto` schemas packed under `protos/`.
- `#24` — Reference workflow templates under `templates/` ([`chat-gateway-mcp-bridge`](../templates/chat-gateway-mcp-bridge/README.md) and [`issue-to-pr-factory`](../templates/issue-to-pr-factory/README.md)).
- `#45` — OpenTelemetry `gen_ai.*` & `process.*` collector configuration, Grafana dashboard panels, and alerting rules ([`deploy/observability/README.md`](../deploy/observability/README.md)).
- `#38` — Upstream OSS SDK readiness, CLI/SDK watchlist, and keep-vs-adopt ADR ([`adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md`](adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md)).

### M10–M12 · Closed Hardening, JetStream Multi-Host Mesh & Zero-Trust Fabric

> **CLI Version Probe-Gate Rule:** Historical observations from older CLI releases are re-verified against current pinned binaries (`claude 2.1.357`, `agy 1.6.3`, `grok 1.0.116`) before adding CLI-specific flags or guards (`#60`, `#73`, `#75`); SDK-owned C# runtime, sandbox, stage-gate, NATS, and wire-leniency fixes proceeded independently.

- **M10 · Correctness, Isolation, Sandbox & Gate Hardening (`milestone/12`, Epic `#65`, `#59`–`#64`, `#80`, Closed):** Cost delta + `IModelPricingCatalog`, human-wait watchdog exemptions, off-actor `can_use_tool`, two-epoch separation (`#59`); cross-`ConfigDirectory` `ForkAsync` + probe-gated CLI parity fixes (`#60`); out-of-process `HolderDaemon` + Linux `bwrap`/`pasta`/`seccomp` + macOS Seatbelt fixes (`#61`); complete SSRF IP classifier, DNS check, container-socket guard & non-Bearer redaction (`#62`); `CommandStageGate` `executed > 0`, `DiffRatchetStageGate` BLOCK test-integrity rules & `CrossModelReviewStageGate` / orchestration hardening (`#63`); revision-gated capability watches, consumer-leak fix, CAS session fencing, APFS case-collision guard & Protobuf/JSON wire leniency (`#64`); concurrent Antigravity OAuth via `AGY_CLI_FORCE_FILE_TOKEN_STORAGE` and per-account `HOME` files (`#80`).
- **M11 · First-Class JetStream Multi-Host Agent Mesh (`milestone/13`, Epic `#72`, `#66`–`#71`, Closed):** `nats-server 2.15.1` CI bump, single `<P>_EVENTS` stream, full 17-field `AgentSessionOptions` forwarding, `Overflow` affinity & `AckOpts.NakDelay` (`#66`); `<P>_LEASES`, reactive quota sync, distributed OAuth mutex & dead-worker takeover (`#67`); `ICollaborationBusHandler`, `<P>_INBOX`, `ISubagentBusHandler` & KV CAS fan-in barriers (`#68`); leaderless `<P>_RUN_IN` `IRunReducer<TState, TInput>` fold (`NatsRunCoordinator<TState, TInput>`), `<P>_GATES`, `IGovernanceLedger` & `AgentWorkItemExecutor` incl. `fx.cancel_agent` (`#69`); streaming `NatsArtifactStore`, `IWorkspaceSynchronizer` & cross-host `SleepAsync()` session migration (`#70`); zero-port NATS-tunneled MCP gateway, `NATS.Client.Services` discovery/drain & AOT-safe `AddNats` DI (`#71`).
- **M12 · Operational Hardening, In-Loop Gates & Zero-Trust Fabric (`milestone/14`, Epic `#79`, `#73`–`#78`, Closed):** SHA-256 CLI pin store with pin-bump re-probe workflow, catalog validation & offline opt-outs (`#73`); `LockfileAdmissionStageGate`, `RiskyPathGlobs` & `AllowMsgSchedules` exact-bytes `UndoWindow` (`#74`); harness-agnostic egress credential-swap proxy & optional probe-gated in-loop hook shim (`#75`); proposal-first autonomy opt-in, authorized hop reset, cache-safe `SkillStatusProbe` & tail lessons injection (`#76`); OTel `gen_ai.*` semconv, per-call `llm_request` spans, `TRACEPARENT` propagation, supervised NATS reconnects & `pbver` immutable capability versions (`#77`); Auth Callout scoped JWT issuer, Edge Leaf Node mirroring & triage/chunking primitives (`#78`).
