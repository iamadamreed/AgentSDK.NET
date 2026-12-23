# 08 · Integration Patterns & Implementation Roadmap

This document shows the three canonical ways open-source adopters integrate **AgentSDK.NET** — from a zero-broker local CLI to a multi-host event-driven software factory — followed by the restructured **M0–M8** implementation and verification roadmap.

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

## 2. Phased Implementation & Verification Roadmap (`M0`–`M8`)

Verified baseline at `main` (`d4c1879`): **18 NuGet packages** (`18 .nupkg` + `18 .snupkg`), **`416` passing / `8` opt-in skipped / `0` failed** across 6 `TUnit` suites × `net10.0;net11.0`, **`84.7%` line / `84.3%` branch** merged hand-written coverage (`eng/coverage.settings.xml`), green CI run `51359687321`.

### M0–M3 · Closed Foundation (`#1`–`#4`)
- **M0 · Live Protocol & Universal Bundle Probes (`#1`, `[CONFIRMED]` 2026-12-23):** Executed scratch-isolated probes against `claude 2.1.357`, `agy 1.6.3`, and `grok 1.0.116`, resolving `P-01`–`P-05` (see [01-charter-and-first-principles.md](01-charter-and-first-principles.md)) and committing 7 scrubbed golden fixtures under `tests/AgentSdk.Harness.Tests/Fixtures/`.
- **M1 · Solution Scaffold, Abstractions, Hosting, Capabilities, MCP & Session (`#2`):** `AgentSDK.slnx` (`net10.0;net11.0`, CPM, `TreatWarningsAsErrors`, `IsAotCompatible`), `AgentSdk.Abstractions`, `AgentSdk.Hosting.Processes`, `AgentSdk.Capabilities`, `AgentSdk.Mcp`, `AgentSdk.Session`, and `ArchitectureTests`.
- **M2 · All Three Lean Harnesses & Cross-Provider Parity Suite (`#3`):** `AgentSdk.Harness.Acp`, `AgentSdk.Harness.Antigravity`, `AgentSdk.Harness.Grok`, `AgentSdk.Harness.Claude`, shared `HarnessConformanceSuite<TDriver>`, and opt-in `AgentSdk.LiveProbes.Tests` (gated on `AGENTSDK_RUN_LIVE_AUTH_PROBES=1`).
- **M3 · Stage Gates, Statechart, Work Queue & Governor (`#4`):** In-memory `AgentSdk.StageGates`, `AgentSdk.Statechart` (fluent DSL, JSON IR, static BFS Path Checker), `AgentSdk.WorkQueue`, plus `AgentSdk.Extensions.AI`, `AgentSdk.Extensions.DependencyInjection`, `AgentSdk.Testing`, and GitHub Actions CI/CD.

### M4 · Verification, Live Harness Parity & Benchmarks (Milestone 5, Epic `#46`, **Next**)
- `#39` — Antigravity `session/set_config_option` + Grok `--reasoning-effort` parity.
- `#40` — Cheapest-model live C# smoke suite (`haiku` / `gemini-helium` / `grok-4.5` @ `low`).
- `#33` — `BenchmarkDotNet` micro-benchmarks for hot paths (`SessionFold`, NDJSON framing, BFS path checking).
- `#41` — `Stryker.NET` mutation testing (`--test-runner mtp`).
- `#42` — Windows CI matrix coverage + Linux `PublishAot=true` verification.

### M5 · NATS Distributed Fabric & Worker Fleet (Milestone 6, Epic `#29`)
- `#18`–`#21` — Implement `AgentSdk.Nats` (explicit `DuplicatesWindow`, `10s AckProgress` timer loop, `MAX_DELIVERIES` advisory handling, W3C `traceparent` + `baggage` propagation), `AgentSdk.Worker` (`WorkerToolchainProbe`, lazy `<P>_CAPABILITIES`/`<P>_ARTIFACTS` bundle caching), `samples/AgentSdk.Worker.Host`, `samples/AgentSdk.Sample.Cli`, and ephemeral `nats-server -js` integration tests (`AgentSdk.Nats.Tests`).

### M6 · Official OSS SDK Adoption (Milestone 7, Epic `#47`)
- `#32`, `#34`–`#37` — Adopt official upstream SDKs where they reduce maintenance without weakening agnostic parity or AOT/trim compatibility.

### M7 · Process Sandboxing & Crash Survival (Milestone 8, Epic `#48`)
- `#23` — `HolderProcessHost` (out-of-process crash survival).
- `#43` — `SandboxedProcessHost` decorator (Linux `bwrap`/`pasta`, macOS Seatbelt).
- `#44` — Adversarial isolation and crash-recovery test suite.

### M8 · Polyglot Interop, Templates & Ecosystem (Milestone 9, Epic `#30`)
- `#22` — Optional `AgentSdk.Serialization.Protobuf` (`agentsdk.session.v1` / `agentsdk.effect.v1` wire interop).
- `#24` — Reference workflow templates (GitHub issue/PR automation, chat gateway MCP bridges).
- `#45` — OpenTelemetry dashboards, Grafana panels, and alerting rules.
- `#38` — Upstream CLI/SDK watchlist and upgrade cadence.
