# 07 · NATS Distributed Feature Library (`AgentSdk.Nats`)

**NATS is strictly an optional Ring 2 feature library.** Every Ring 0 and Ring 1 primitive operates against narrow abstract interfaces (`ISessionJournal`, `ISessionRegistry`, `IWorkQueue`, `ICapabilityRegistry`, `IArtifactStore`, `IAgentGovernor`). Installing `AgentSdk.Nats` + `AgentSdk.Worker` plugs the entire distributed fleet underneath those exact interfaces without changing a line of consumer, capability, gate, or statechart code.

> **Current implementation status (M7, `#18`–`#21` — Implemented & Tested):** `AgentSdk.Nats`, `AgentSdk.Worker`, `samples/AgentSdk.Worker.Host`, and `tests/AgentSdk.Nats.Tests` are implemented and verified (`28/28` tests passing on both `net10.0` and `net11.0` against ephemeral `nats-server -js` and `Testcontainers.Nats`). `NatsWorkQueue` uses three disjoint per-lane pull consumers (`fx_workers_p0`, `fx_workers_p1`, `fx_workers_p2`) with actual lease-attempt tracking in `<P>_META` (`fxlease.<seq>`) so candidate priority skips never consume `WorkItem.MaxDeliver`.

---

## 1. Modular Interface Mapping

| Ring 1 Interface | In-Memory Default (Tests / Local) | `AgentSdk.Nats` Distributed Implementation *(M5)* |
|---|---|---|
| `ISessionJournal` | `InMemorySessionStore` (`AgentSdk.Session`) | JetStream per-session stream `<P>_EV_<sid>` (`ExpectLastSequence` CAS + `Nats-Msg-Id`) |
| `ISessionRegistry` | `InMemorySessionStore` (`AgentSdk.Session`) | JetStream KV `<P>_SESSIONS` (CAS revision updates) |
| `ISendInbox` *(planned, M5)* | — *(in-runtime channel)* | JetStream stream `<P>_SENDS` (client-idempotent admission) |
| `IWorkQueue` | `InMemoryWorkQueue` (`AgentSdk.WorkQueue`) | JetStream `WorkQueue` stream `<P>_FX` (`30s AckWait` + `10s AckProgress` heartbeats) |
| `IRunInputLog` *(planned, M5)* | — *(in-memory driver)* | JetStream stream `<P>_RUN_IN` (durable statechart inputs & effect results) |
| `ICapabilityRegistry` | `InMemoryCapabilityRegistry` (`AgentSdk.Capabilities`) | JetStream KV `<P>_CAPABILITIES` (watchable hot-reload of `AgentPackage`, `SkillManifest`, and `CanonicalMcpServer` records) |
| `IArtifactStore` | `InMemoryArtifactStore` (`AgentSdk.Session`) | JetStream Object Store `<P>_ARTIFACTS` (SHA-256 verified skill archives, checkpoints, run artifacts) |
| `IRealtimeBus` *(planned, M5)* | — *(local event stream)* | Core NATS Pub/Sub + Request/Reply (`ag.session.*`, `ag.dev.<cid>.live`) |
| `WorkerRegistry` *(planned, M5)* | Local single-node | JetStream KV `<P>_WORKERS` (TTL heartbeat presence, probed `InstalledToolchain[]`, `HostCapabilities[]`, load, accounts) |

---

## 2. Subject, Stream, KV & Object Store Topology

All subjects are built exclusively through `SubjectRegistry` using a configurable root prefix `<p>` (default **`ag`** / **`AG_`**, overridable via `NatsFabricOptions.SubjectPrefix`).

| Layer | Name / Subject Pattern | NATS Primitive | Purpose & Guarantees |
|---|---|---|---|
| **Session Create / List** | `<p>.session.create`, `<p>.session.list`, `<p>.worker.<wid>.session.create` | Core NATS Request/Reply | Idempotent session creation & fleet discovery |
| **Session Operations** | `<p>.session.<sid>.{attach,page,snapshot,send,answer,control,ack,detach,fork}` | Core NATS Request/Reply | Served by the single worker currently owning `<sid>` |
| **Live Client Fanout** | `<p>.dev.<clientId>.live` | Core NATS Pub/Sub | Volatile `ContentDeltaEvent` + `FlowControlEvent` heartbeats + live durable pushes |
| **Governed Agent Bus** | `<p>.gov.in.<sid>`, `<p>.inbox.<sid>` | Core NATS → JetStream | Only Governor identity may publish into `<p>.inbox.<sid>`; enforces hop/depth/ACL checks |
| **Session Event Journal** | Stream `<P>_EV_<sid>`, Subject `<p>.ev.<sid>` | JetStream (`Limits`, File) | Contiguous `seq 1..N`, fenced by `ExpectLastSequence` + `Nats-Msg-Id` dedup |
| **Send Inbox** | Stream `<P>_SENDS`, Subject `<p>.sends.<sid>` | JetStream (`Limits`, File) | Durable idempotent prompt/inbox admission |
| **Work Queue** | Stream `<P>_FX`, Subjects `<p>.fx.host.<wid>.<lane>`, `<p>.fx.pool.<profile>.<os>.<harness>.<lane>` | JetStream (`WorkQueue`, File) | Distributed effects (`session_open`, `work`, `verify`, `commit`, `session_close`, `spawn`) |
| **Run Input Log** | Stream `<P>_RUN_IN`, Subject `<p>.run.in.<runId>` | JetStream (`Limits`, File) | Durable statechart inputs & `GateVerdict` / `WorkResult` completions |
| **Session Registry** | KV `<P>_SESSIONS` | JetStream KV (CAS) | Owner worker, provider, account affinity, journal epoch, state, `RunId`, workspace metadata |
| **Worker Registry** | KV `<P>_WORKERS` | JetStream KV (TTL heartbeat) | Worker ID, OS/arch, installed harnesses + CLI pins, probed `Toolchains` (`dotnet`, `bw`, `git`, `gh`), `HostCapabilities` (e.g., `bw-daemon-socket`), free slots, active accounts |
| **Capabilities Registry** | KV `<P>_CAPABILITIES` | JetStream KV (watchable) | Versioned `AgentPackage` (`dotnet-expert`, `pr-reviewer`), `SkillManifest` (`bitwarden`, `agentskills.io`), and `CanonicalMcpServer` records hot-reloaded by workers |
| **Meta, Locks & Quotas** | KV `<P>_META` | JetStream KV (CAS) | Checkpoints, memoized effect results, create keys, worker epochs, per-account quota windows |
| **Artifact Store** | Object Store `<P>_ARTIFACTS` | JetStream Object Store (SHA-256) | Content-addressed skill/plugin archives (pulled & cached on demand by workers), run artifacts (`BRIEF.md`, `PLAN.md`, `FINDINGS.json`), compressed session checkpoints, git bundles |

### Lost-Ack Recovery on `ExpectLastSequence`
Because JetStream evaluates `ExpectLastSequence` **before** checking the `Nats-Msg-Id` duplicate window, a retry after a dropped network acknowledgement returns `WrongLastSequence` even though the original event actually landed. `NatsSessionJournal.AppendAsync` handles this deterministically: on `WrongLastSequence`, it reads back the journal message at `expectedSeq + 1` and compares its `Nats-Msg-Id`. If equal, it returns the landed sequence as idempotent success; otherwise, it fails closed with `SessionConflictException` (split-brain guard).

### Operational JetStream Invariants (Verified NATS Pitfalls)
1. **Explicit `DuplicatesWindow` everywhere:** JetStream defaults `duplicate_window` to `0` on sourced/aggregated streams — always set `DuplicatesWindow > 0` explicitly on every `StreamSpec`.
2. **Explicit `10s AckProgress` timer loop:** No major NATS SDK (`nats.go`, `NATS.Net`, `async-nats`) automatically sends `AckProgress` heartbeats for long-running handlers. `AgentSdk.Worker` runs a dedicated timer extending the `30s AckWait` lease every `10s` while the child CLI process is alive.
3. **Poison-message advisory handling (no stalled ack floor):** Messages exhausting `MaxDeliver` remain in the stream unless explicitly handled. Workers subscribe to `$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES`, emit an escalation event, and `Term` the poison item so healthy queues never stall.
4. **W3C `traceparent` + `baggage` propagation:** The repo pins `NATS.Net 3.4.1`; during **M7 (`#18`–`#21`)**, verify whether W3C `baggage` propagation and JetStream pull-consumer `FetchAsync` spans are built in, and ship a `CompositeTextMapPropagator` helper plus manual pull-span instrumentation wherever needed.
5. **Auth Callout best practice:** Pair Operator Mode JWT/NKeys with a standard framework such as `Synadia.AuthCallout` (avoiding hand-rolled server-key audience and XKey bugs). Drop unauthorized auth-callout requests silently rather than replying.
6. **Admission, circuit-breaker & holder integration (`M5` / `M6`):** `AgentSdk.Worker` pull loops consult `IHostAdmissionController` and `ICrashLoopBreaker` before fetching new work (pausing fetches instead of burning `MAX_DELIVERIES` when RAM/disk or provider breakers trip), and compose `SandboxedProcessHost` + `HolderProcessHost` (`TryReattachAsync`) for zero-dropped-turn rolling worker restarts.
7. **Fleet-wide account pool & refresh CAS (`M5.5` → `M7`):** `AgentSdk.Nats` backs `IAccountPool` quota/cooldown state (`<P>_META` keys such as `quota.<provider>.<accountId>` with absolute UTC `BlockedUntilUtc`) and `IOAuthRefreshCoordinator` distributed locks + write-ahead refresh claim journals via JetStream KV CAS so when Worker 1 exhausts or rotates a shared account, Workers 2–N adopt the cooldown/receipt immediately without replay revocations.

### On-Demand Universal Bundle Distribution
Workers **never** bake skill catalogs or agent folders into their Docker images:
1. Publishing a new version of `dotnet-expert` or `bitwarden` uploads its SHA-256 tarball to `<P>_ARTIFACTS` and updates its manifest in `<P>_CAPABILITIES`.
2. Every worker watches `<P>_CAPABILITIES`, lazily downloads missing SHA-256 archives into its local read-only cache, and materializes them cleanly per session via `IBundleMaterializer` (see [04-universal-agents-skills-mcp-and-tooling.md](04-universal-agents-skills-mcp-and-tooling.md)).

---

## 3. Strict Stream & Bucket Spec Validation

Fail-closed fabric design requires **every stream and KV bucket limit to be explicit** before touching NATS. Zero (`0`) means "omitted" and throws immediately; unbounded limits must opt in via `FabricLimits.Unlimited = -1`.

```csharp
namespace AgentSdk.Nats.Fabric;

public static class FabricLimits
{
    public const long Unlimited = -1;
}

public sealed record StreamSpec
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Subjects { get; init; }
    public required StreamStorage Storage { get; init; }       // File | Memory
    public required StreamRetention Retention { get; init; }   // Limits | Interest | WorkQueue
    public required StreamDiscard Discard { get; init; }       // Old | New
    public required TimeSpan MaxAge { get; init; }             // > 0 or TimeSpan.FromTicks(-1)
    public required long MaxBytes { get; init; }               // > 0 or FabricLimits.Unlimited
    public required long MaxMsgs { get; init; }                // > 0 or FabricLimits.Unlimited
    public required int MaxMsgSize { get; init; }              // > 0 or -1
    public required TimeSpan DuplicatesWindow { get; init; }   // Always explicit and > 0
    public required int Replicas { get; init; }                // Explicitly 1 or 3+
}
```

---

## 4. Pluggable Wire Serialization (`IAgentSerializer`)

```csharp
namespace AgentSdk.Abstractions.Serialization;

public interface IAgentSerializer
{
    string ContentType { get; }
    string SchemaVersion { get; }
    ReadOnlyMemory<byte> Serialize<T>(T value);
    T Deserialize<T>(ReadOnlySpan<byte> payload);
}
```

- **Default:** `SystemTextJsonAgentSerializer` using `[JsonSerializable]` source-generated `JsonSerializerContext` (AOT/trim-safe, zero reflection, unknown-field tolerant for rolling upgrades).
- **Optional Interop *(M9.1, `#22` — Implemented & Tested)*:** `AgentSdk.Serialization.Protobuf` provides `ProtobufAgentSerializer` (`ContentType`: `application/x-protobuf`) implementing `IAgentSerializer` for **`agentsdk.session.v1`** (`Protos/agentsdk/session/v1/session.proto`) and **`agentsdk.effect.v1`** (`Protos/agentsdk/effect/v1/effect.proto`), allowing `.NET` clients and workers to interoperate directly with Go, Rust, Swift, or TypeScript services over NATS. Both `.proto` contracts are packed under `protos/` in the NuGet package.
- Every NATS message carries `Content-Type` and `X-AgentSdk-Schema` headers so mixed-version readers fail gracefully or skip unknown variants.

---

## 5. Multi-Host Topology, Profiles & Workspace Transport

### 5.1 NATS Operator Mode & Environment Isolation
- Each environment/profile (e.g., `prod`, `staging`, `personal`) is an isolated **NATS account** with scoped signing keys per role (`gateway`, `worker`, `governor`, `client`).
- Workers in one account physically cannot subscribe to or publish into another account's sessions, KV buckets, or artifacts.
- Only the `governor` signing key holds publish permission to `<p>.inbox.<sid>`, guaranteeing agents cannot spoof each other or bypass hop limits.

### 5.2 Edge Resilience (Leaf Nodes)
- Intermittent hosts (e.g., macOS hardware workers for Xcode/Swift builds) connect to the central NATS hub as **leaf nodes** with preloaded credentials and local JetStream mirroring for small read-only buckets (`<P>_CAPABILITIES`).
- Long-running cloud/on-prem work never runs solely on a laptop; if a leaf disconnects mid-session, core factory runs keep progressing on server workers and the client catches up cleanly via `AttachRequest(afterSeq, epoch)`.

### 5.3 Multi-Host Workspace Transport
- **Same host (`Warm`, `Resume`, `Fork`):** Isolated per-session git clone borrowing from a local read-only git object mirror (fast, zero network copy, hard file boundary vs linked worktrees).
- **Cross-host handoff (`Implement` on Host A → `Review` / macOS build on Host B):**
  - Tracked code moves via git branch (`factory/<run-id>`) or compressed git bundles uploaded to `<P>_ARTIFACTS`.
  - Non-git context (`BRIEF.md`, `PLAN.md`, `FINDINGS.json`, review reports) moves exclusively via `<P>_ARTIFACTS`.
  - Session transcript checkpoints (for deliberate cross-host migration) are compressed and SHA-256 verified in `<P>_ARTIFACTS`. For Antigravity (`agy 1.6.3`), M0 `P-04` `[CONFIRMED]` that the minimal cross-host checkpoint is the single SQLite file **`conversations/<sessionId>.db`** (restores via `session/load` with 2 replay updates or `session/resume` with 0 replay updates).

### 5.4 End-to-End Multi-Host Software Factory Sequence

```mermaid
sequenceDiagram
    participant A as Host Gateway (Stateless)
    participant N as NATS Fabric + Governor
    participant WA as Worker A (Linux · Antigravity)
    participant WB as Worker B (Linux · Grok Build)
    participant WC as Worker C (Linux · Claude Opus)

    A->>N: Submit Run (Issue #482) -> AG_RUN_IN
    N->>WA: Dispatch Plan (fx.pool.prod.linux.antigravity.p1)
    WA->>N: Fetch agent/skill bundle from AG_CAPABILITIES + AG_ARTIFACTS
    WA->>N: Write PLAN.md -> AG_ARTIFACTS + yield submit_plan
    WA->>WA: Sleep CLI (0 MB RAM)
    N->>A: InteractionRequestedEvent -> Chat / Web UI
    A->>N: Human Approves Plan (ResolveInteraction)

    N->>WB: Dispatch dotnet-expert (fx.pool.prod.linux.grok.p1)
    WB->>N: Materialize bitwarden + skills -> Read PLAN.md -> Implement on factory/482
    WB->>WB: Run Deterministic Verify Gate (dotnet build/test/diff)
    Note over WB: Verify passes -> Push candidate SHA

    N->>WC: Dispatch pr-reviewer (fx.pool.prod.linux.claude.p1)
    WC->>N: Read PLAN.md + diff -> Write REVIEW.json (Approved)
    N->>A: ShipGate Passed -> Open PR / Notify Human
```
