# AgentSDK.NET

Modular `.NET 10 / .NET 11` (`net10.0;net11.0`) primitives for multi-harness agent sessions (**Claude Code**, **Antigravity (`agy`)**, **Grok Build (`grok`)**) and distributed software factories, with **NATS** as an optional composable feature library.

> **Status:** All **11 Milestones (`M0–M9`)** and all **18 packages** implemented and verified (`938` passing, `20` skipped, `0` failed across 7 `TUnit` suites × `net10.0;net11.0`; **`84.6%` line / `78.6%` branch** merged coverage; Stryker.NET mutation scores `+11.2 pp` to `+31.0 pp` across 5 core targets; `18 .nupkg` + `18 .snupkg`; `benchmarks/AgentSdk.Benchmarks` & `samples/AgentSdk.AotSmoke`; 5-job CI matrix including Windows, `nats-server`, & Linux NativeAOT). See [docs/10-implementation-tracker.md](docs/10-implementation-tracker.md).

---

## Core Thesis

Most agent SDKs fail in one of two ways: either they wrap a raw terminal PTY and lose structured turn boundaries, usage accounting, and schema enforcement, or they chase every proprietary vendor `_meta` feature and collapse into brittle, single-vendor maintenance debt.

**AgentSDK.NET** takes the agnostic-parity middle ground:

- **Harnesses are lean execution engines.** Claude Code, Antigravity, and Grok Build are driven strictly for model intelligence, local tool execution, prompt caching, structured turn streaming, and core lifecycle primitives (`Warm`, `Sleep`, `Resume`, `Fork`, `Cancel`, MCP attach).
- **The SDK owns every higher-level capability.** Universal **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (`bitwarden`, `agentskills.io` catalogs), **MCP servers & gateway** (`postgres-mcp`, `github`), **Tooling** (`ToolCapability`, host toolchains), cross-model `send_message`, fabric subagents, human-in-the-loop gates, guarded Harel/XState-style statecharts, deterministic stage gates, work queues, and multi-host placement live in universal, model-agnostic primitives—so Claude, Antigravity, and Grok collaborate as equals across hosts with zero repo pollution.
- **NATS is a feature library, not a hard dependency.** Primitives 1–7 run 100% in-memory on a laptop with zero broker required. Adding `AgentSdk.Nats` and `AgentSdk.Worker` distributes the exact same sessions, capabilities, subagents, gates, statecharts, and queues across a multi-host fleet.

---

## Concentric Modular Rings

```mermaid
flowchart TB
    subgraph Ring2["Ring 2 — Optional Feature Libraries (Distributed & Ops)"]
        Nats["AgentSdk.Nats\n(JetStream · KV · Object Store · Core NATS · Governor)"]
        Worker["AgentSdk.Worker\n(Distributed Host Daemon · Drain · Placement)"]
        Proto["AgentSdk.Serialization.Protobuf\n(Protobuf v3 Wire Contracts · Polyglot Interop)"]
        ExtAi["AgentSdk.Extensions.AI\n(Optional IChatClient / AIFunction Bridge)"]
        Testing["AgentSdk.Testing\n(Fakes · InMemoryHarnessDriver · Fault Injection)"]
        HostAdv["Holder & Sandbox ProcessHosts\n(Crash Survival · bwrap / Seatbelt)"]
        Otel["Telemetry & Cost Accounting\n(BCL gen_ai.* OTel · CacheReadRatio)"]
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
        Process["AgentSdk.Hosting.Processes\n(IProcessHost · LocalProcessHost · Line/JSON-RPC)"]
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
| 1 | **Transport & Process** | `AgentSdk.Hosting.Processes` | Numbered NDJSON framing, JSON-RPC 2.0, clean-env child process hosting, FD/file credential delivery, isolated git clone workspace slots | None |
| 2 | **Harness** | `AgentSdk.Harness.Acp`, `.Antigravity`, `.Grok`, `.Claude` | Lean launch planning + wire translation (`Warm`, `Sleep`, `Resume`, `Fork`, `Cancel`, MCP attach, telemetry opt-out) | None |
| 3 | **Session** | `AgentSdk.Session` | Single-writer actor, pure `SessionFold` reducer, Yield-and-Hibernate (`0 MB` parked RAM), prompt-cache preservation, `InMemorySessionStore` | None |
| 4 | **MCP Bus & Gateway** | `AgentSdk.Mcp` | Stateless Streamable HTTP MCP (`2026-07-28`) server (6 cross-model tool packs) + `McpGateway` proxy (auth injection, SSE→HTTP bridge, tool filters) | None |
| 5 | **Universal Capabilities** | `AgentSdk.Capabilities` | Author-once **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (`bitwarden`, `agentskills.io`), **MCP specs**, and **Tooling** compiled into isolated per-session bundles (zero repo pollution) | None |
| 6 | **Stage Gate** | `AgentSdk.StageGates` | Deterministic build/test/diff/ratchet/schema gates, adversarial cross-model reviews, risk-triggered human gates, circuit-broken retries | None |
| 7 | **Statechart** | `AgentSdk.Statechart` | Pure `(State, Input) -> (State, Effects)` hierarchical/parallel/history engine with guarded model decisions, child DAGs, and CI BFS path checker | None |
| 8 | **Work Queue & NATS** | `AgentSdk.WorkQueue` (contracts) + `AgentSdk.Nats`, `AgentSdk.Worker` (feature) | Affinity & capability pool routing, `p0/p1/p2` anti-deadlock lanes, `<5m` fork cache scheduling, `10s AckProgress` leases, JetStream journals, KV registries, Object Store artifacts, Governor | `NATS.Net 2.7+` (feature library only) |

---

## Documentation Index

- [CLAUDE.md](CLAUDE.md) — Standing engineering rules, OSS purity policy, modular boundaries, universal capability parity, cache/RAM discipline, and CLI probe hygiene.
- [docs/01-charter-and-first-principles.md](docs/01-charter-and-first-principles.md) — Mission, agnostic parity spectrum, `.NET 10 / .NET 11` runtime rationale, verified CLI/SDK ground truth (`[CONFIRMED]`), resolved Milestone 0 probes (`P-01`–`P-05`, `[CONFIRMED]`), and explicit non-goals.
- [docs/02-architecture-and-layers.md](docs/02-architecture-and-layers.md) — Solution topology (`AgentSDK.slnx`), dependency matrix enforced by `ArchitectureTests`, value objects, exception hierarchy, and top-level `IAgentClient`/`IAgentSession` contracts.
- [docs/03-harness-and-session-engine.md](docs/03-harness-and-session-engine.md) — Minimal `IHarnessDriver`/`IHarnessConnection` contracts, safe workspace cloning, `MaterializedBundle` + runtime permission callback, shared ACP v1 reuse, `Warm -> Sleep -> Resume -> Fork` lifecycle, prompt-cache preservation invariants, `AgentEvent` hierarchy, and `SessionFold` actor design.
- [docs/04-universal-agents-skills-mcp-and-tooling.md](docs/04-universal-agents-skills-mcp-and-tooling.md) — **`AgentSdk.Capabilities`**: universal **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (worked `bitwarden` CLI case study & `agentskills.io` portability), **MCP** (`CanonicalMcpServer` + `McpGateway`), and **Tooling** (`ToolCapability`, double enforcement, `WorkerToolchainProbe`) across all 3 harnesses.
- [docs/05-worker-mcp-collaboration-bus.md](docs/05-worker-mcp-collaboration-bus.md) — Embedded stateless Streamable HTTP (`2026-07-28`) Worker MCP server, `McpGateway` loopback routing, all 6 built-in cross-model tool packs, and Yield-and-Hibernate execution flow.
- [docs/06-orchestration-gates-and-queues.md](docs/06-orchestration-gates-and-queues.md) — Two-tier subagent governance (`IAgentGovernor`), two-level Harel/XState-style orchestration and static BFS Path Checker, composable `StageGate` pipeline, and anti-deadlock affinity/pool `WorkQueue` with `<5m` fork scheduling.
- [docs/07-nats-distributed-feature.md](docs/07-nats-distributed-feature.md) — How `AgentSdk.Nats` plugs into Rings 0–1, complete subject/stream/KV/Object Store topology (`<P>_CAPABILITIES`, `<P>_WORKERS`, `<P>_ARTIFACTS`), strict limit validation, `10s AckProgress` leases, advisory DLQ handling, W3C `baggage` tracing, pluggable `IAgentSerializer`, Operator Mode profiles, and leaf nodes.
- [docs/08-integration-patterns-and-roadmap.md](docs/08-integration-patterns-and-roadmap.md) — Three canonical OSS integration patterns (embedded local SDK, stateless gateway + distributed worker fleet, event-driven issue-to-PR software factory) and M0–M9 implementation & verification roadmap.
- [docs/09-dev-tooling-skills-and-best-practices.md](docs/09-dev-tooling-skills-and-best-practices.md) — Official `.NET` team Agent Skills (`dotnet/skills`, `TUnit`), `.slnx`/`global.json`/CPM/AOT/SourceLink packaging, 4-plane Roslyn & `ArchUnitNET` gates, `System.IO.Pipelines` & `Channel<T>` runtime patterns, `TUnit` + `FakeTimeProvider` testing, `gen_ai.*` OTel, and NuGet OIDC Trusted Publishing.
- [docs/10-implementation-tracker.md](docs/10-implementation-tracker.md) — Live milestone, epic, issue, package maturity, and test-baseline tracker synced with GitHub Issues.
- [docs/adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md](docs/adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md) — Upstream OSS SDK readiness evaluation (`XState`, `StreamJsonRpc`, ACP, Anthropic, `CliWrap`) and keep-vs-adopt ADR.
- [templates/README.md](templates/README.md) — Reference workflow templates (`chat-gateway-mcp-bridge` and `issue-to-pr-factory`).
- [deploy/observability/README.md](deploy/observability/README.md) — OpenTelemetry `gen_ai.*` & `process.*` collector config, Prometheus alert rules, and Grafana worker-fleet dashboard.
- [CONTRIBUTING.md](CONTRIBUTING.md) — Architecture rules, local setup, 5-axis label taxonomy, `MinVer` release tag conventions, and PR workflow.
- [SECURITY.md](SECURITY.md) — Vulnerability reporting policy and defense-in-depth process/credential isolation boundaries.
