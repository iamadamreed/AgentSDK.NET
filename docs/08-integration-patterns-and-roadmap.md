# 08 · Integration Patterns & Implementation Roadmap

This document shows the three canonical ways open-source adopters integrate **AgentSDK.NET** — from a zero-broker local CLI to a multi-host event-driven software factory — followed by the Milestone 0–5 implementation and verification roadmap.

---

## 1. Three Canonical Integration Patterns

### Pattern 1 · Embedded Local Engine (`DirectAgentClient` — Zero NATS)

Ideal for CLI utilities, desktop applications, CI steps, and fast deterministic unit/integration tests.

- Uses Ring 0 (`Hosting.Processes` + `Harness.*`) and Ring 1 (`Capabilities` + `Mcp` + `Session` + optional `StageGates`/`Statechart`).
- Zero broker, zero external daemon, zero network dependencies beyond model API inference.
- Switch between **Claude Code**, **Antigravity (`agy`)**, and **Grok Build (`grok`)** via a single `Provider` field on `AgentSessionOptions` / `AgentRunRequest`.

---

### Pattern 2 · Stateless Web/Chat Gateway + Distributed Worker Fleet (`NatsAgentClient` + `AgentSdk.Worker`)

The standard pattern for upgrading any single-host agent or bot server into a resilient, horizontally scaled fleet:

| Single-Host Anti-Pattern | Distributed Pattern with AgentSDK.NET |
|---|---|
| Web/chat API container embeds CLI binaries and spawns subprocesses locally | Host application becomes a **stateless NATS gateway** (`NatsAgentClient`) with zero CLI binaries in its image; `AgentSdk.Worker.Host` scales across Linux build VMs, GPU nodes, and macOS workers. |
| Locked to one CLI/provider | Per-agent / per-stage multi-harness routing across **Claude Code**, **Antigravity**, and **Grok Build** with cross-provider fallback chains. |
| Skills & agent prompts baked into container images | Published as versioned manifests (`<P>_CAPABILITIES` KV) and SHA-256 archives (`<P>_ARTIFACTS` Object Store), materialized cleanly per session with zero repo pollution. |
| In-memory session dictionaries & volatile sequence numbers | Durable JetStream journal `<P>_EV_<sid>` + `<P>_SESSIONS` KV; gateway restarts lose zero events or sequence continuity. |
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

---

## 2. Phased Implementation & Verification Roadmap

### Milestone 0 · Live Protocol & Universal Bundle Probes (`[NEEDS-PROBE]` Gate)
- Execute scratch-isolated scripts against local `claude 2.1.356`, `agy 1.6.2`, and `grok 1.0.116` to resolve `P-01`..`P-05` (see [01-charter-and-first-principles.md](01-charter-and-first-principles.md)).
- Specifically prove `P-05`: one canonical `dotnet-expert` agent + `bitwarden`-shaped skill (`SKILL.md` + `bin/` wrapper + `references/`) + loopback HTTP MCP server discovered and executed identically with zero repo pollution across all 3 harnesses.
- Save scrubbed golden JSON-RPC/NDJSON captures in `tests/AgentSdk.Harness.Tests/Fixtures/`.
- **Exit Criteria:** Zero open `[NEEDS-PROBE]` items blocking driver or materializer design; zero touches to `~/.claude`, `~/.grok`, or `~/.gemini`.

### Milestone 1 · Solution Scaffold, Abstractions, Hosting, Capabilities, MCP & Session
- Create `Directory.Build.props` (`net10.0;net11.0`, `TreatWarningsAsErrors`, `EnforceCodeStyleInBuild`), `Directory.Packages.props`, and `AgentSDK.slnx`.
- Implement `AgentSdk.Abstractions`, `AgentSdk.Hosting.Processes` (including safe `git clone --no-local --reference` + disabled hooks), `AgentSdk.Capabilities` (`AgentPackage`, `SkillPackage`, `CanonicalMcpServer`, `ToolCapability`, `IBundleMaterializer`, `ClaudeMarkdownImporter`, `AgentSkillsDirectoryLoader`, `ManifestPackageLoader`), `AgentSdk.Mcp` (`MCP 2026-07-28` stateless Streamable HTTP + `McpGateway` SSE→HTTP proxy + auth injection + tool filters), and `AgentSdk.Session` (`SessionFold`, `SessionRuntime`, `IPermissionPolicy`, `InMemorySessionStore`, `DirectAgentClient`).
- **Exit Criteria:** `ArchitectureTests` enforce zero NATS / sibling-driver leaks; unit tests verify `SessionFold` determinism, Yield-and-Hibernate transitions, `bitwarden` skill import/normalization, deterministic sorted MCP schemas, and `cache.miss_on_resume` detection.

### Milestone 2 · All Three Lean Harnesses & Cross-Provider Parity Suite
- Implement `AgentSdk.Harness.Acp`, `AgentSdk.Harness.Antigravity`, `AgentSdk.Harness.Grok`, and `AgentSdk.Harness.Claude` (~250–350 lines per concrete driver).
- Build shared **`HarnessConformanceSuite<TDriver>`** verifying launch isolation (including Grok `externalCompat` isolation and Claude `$CLAUDE_CONFIG_DIR/skills` staging), `CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1`, telemetry opt-out, `Warm` multi-turn, `Sleep`, `Resume`, `Fork`, `Cancel`, MCP attach, `dotnet-expert` / `pr-reviewer` / `bitwarden` parity, runtime tool-permission callbacks, and `CacheReadRatio` reporting — plus opt-in `AgentSdk.LiveProbes.Tests`.
- **Exit Criteria:** All 3 harnesses pass the shared conformance suite cleanly with target `git status` empty.

### Milestone 3 · Stage Gates, Statechart, Work Queue & Governor (In-Memory)
- Implement `AgentSdk.StageGates`, `AgentSdk.Statechart` (fluent DSL + JSON IR + static BFS Path Checker), and `AgentSdk.WorkQueue` (`InMemoryWorkQueue`, `IAgentGovernor`, affinity/pool + `RequiredToolchains` routing, `p0/p1/p2` lanes, `<5m` fork cache-window priority).
- **Exit Criteria:** A full multi-agent (`dotnet-expert` + cross-model `pr-reviewer` + `security-auditor`), parallel-review, subagent-spawning software factory run executes end-to-end **in-memory in <1 second** with deterministic replay and CI path-check proof.

### Milestone 4 · NATS Distributed Feature Library & Worker Host
- Implement `AgentSdk.Nats` (with explicit `DuplicatesWindow`, `10s AckProgress` timer loop, `MAX_DELIVERIES` advisory handling, and W3C `traceparent` + `baggage` propagation), `AgentSdk.Worker` (with `WorkerToolchainProbe` + lazy `<P>_CAPABILITIES`/`<P>_ARTIFACTS` bundle caching), `AgentSdk.Extensions.DependencyInjection`, `samples/AgentSdk.Worker.Host`, and `samples/AgentSdk.Sample.Cli`.
- Run `AgentSdk.Nats.Tests` against an ephemeral local `nats-server -js` (`--no-context`).
- **Exit Criteria:** Proven multi-worker capability + toolchain placement, host-affinity fallback on dead heartbeat, `ExpectLastSequence` CAS + lost-ack recovery, `10s AckProgress` crash redelivery, cursor replay across disconnects, live capability hot-reload, and parent Yield-and-Hibernate deadlock freedom.

### Milestone 5 · Production Hardening & Polyglot Interop
- Implement optional `AgentSdk.Serialization.Protobuf` (`agentsdk.session.v1` / `agentsdk.effect.v1` wire interop).
- Add `HolderProcessHost` (out-of-process crash survival) and `SandboxedProcessHost` decorator (Linux `bwrap`/`pasta`, macOS Seatbelt).
- Add reference templates for GitHub issue/PR automation, chat gateway MCP bridges, and OpenTelemetry dashboards.
