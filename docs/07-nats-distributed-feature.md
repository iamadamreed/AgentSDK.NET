# 07 · NATS Distributed Feature Library (`AgentSdk.Nats`)

**NATS is strictly an optional Ring 2 feature library.** Every Ring 0 and Ring 1 primitive operates against narrow abstract interfaces (`ISessionJournal`, `ISessionRegistry`, `IWorkQueue`, `ICapabilityRegistry`, `IArtifactStore`, `IAgentGovernor`, `IRunReducer<TState, TInput>`). Installing `AgentSdk.Nats` + `AgentSdk.Worker` plugs the entire distributed fleet underneath those exact interfaces without changing a line of consumer, capability, gate, or Behavior Tree code.

> **Current implementation status (M7 / M11 / M12 / `v0.1.0-preview.4` — Implemented & Verified):** `AgentSdk.Nats`, `AgentSdk.Worker`, `samples/AgentSdk.Worker.Host`, and `tests/AgentSdk.Nats.Tests` are implemented and verified (**`134/134`** tests passing on both `net10.0` and `net11.0`, `268` total, against ephemeral `nats-server 2.15.1 -js` and `Testcontainers.Nats`). Wire serialization routes through cached `AgentNatsSerializer<T>` (`INatsSerializer<T>` writing straight into `IBufferWriter<byte>` and decoding `ReadOnlySequence<byte>`), `NatsJsonContext` keeps `Options.Converters.Count == 0` (`CanUseSerializeHandler == true`), `SubjectRegistry` caches constant stream/bucket/wildcard names and validates tokens via SIMD `SearchValues<char>`, and `NatsTracePropagator` uses zero-alloc empty/single-baggage and `stackalloc` `traceparent` paths. `NatsWorkQueue` uses three disjoint per-lane pull consumers (`fx_workers_p0`, `fx_workers_p1`, `fx_workers_p2`) plus per-worker strict-host durable consumers (`fx_strict_<wid>_<lane>`) with actual lease-attempt tracking in `<P>_META` (`fxlease.<seq>`) so candidate priority skips never consume `WorkItem.MaxDeliver`.

---

## 1. Modular Interface Mapping

| Ring 1 Interface | In-Memory Default (Tests / Local) | `AgentSdk.Nats` Distributed Implementation *(Implemented — M7 / M11 / M12)* |
|---|---|---|
| `ISessionJournal` | `InMemorySessionStore` (`AgentSdk.Session`) | JetStream single `<P>_EVENTS` stream (`ExpectedLastSubjectSequence` + `FilterSubjects` + `LastBySubj`, `M11.1` `#66`) |
| `ISessionRegistry` | `InMemorySessionStore` (`AgentSdk.Session`) | JetStream KV `<P>_SESSIONS` (CAS revision updates + `WorkerEpoch` zombie fencing, `#64`) |
| `ICollaborationBusHandler` / `ISendInbox` | `InMemoryCollaborationBusHandler` (`AgentSdk.Session`, `#68`) | JetStream stream `<P>_INBOX` (`ag.inbox.<sid>` + `ag.status.<runId>.<agentSlug>` `LastPerSubject`, coalesced `p0` wakes, `#68`) |
| `IWorkQueue` | `InMemoryWorkQueue` (`AgentSdk.WorkQueue`) | JetStream `WorkQueue` stream `<P>_FX` (`30s AckWait`, `10s AckProgress`, `AckOpts.NakDelay`, `Overflow` affinity, `#66`) |
| `IBehaviorDecisionHandler` / `IRunInputLog` | In-memory `BehaviorTreeEngine` / `IRunReducer<TState, TInput>` runner | JetStream stream `<P>_RUN_IN` via `NatsRunCoordinator<TState, TInput>` (leaderless OCC fold + `fx-<runId>-<seq>-<i>`, incl. `fx.cancel_agent`) |
| `IHumanGateBusHandler` | In-memory pending interaction store | JetStream stream `<P>_GATES` (`DeliverPolicy.LastPerSubject` for late-attaching UIs, `#69`) |
| `IGovernanceLedger` | `InMemoryGovernanceLedger` (`AgentSdk.WorkQueue`, `#69`) | JetStream KV `<P>_META` CAS (`gov.run.<rootRunId>`) + `<p>.run.cancel.<sid>` subtree broadcast (`#69`) |
| `ICapabilityRegistry` | `InMemoryCapabilityRegistry` (`AgentSdk.Capabilities`) | JetStream KV `<P>_CAPABILITIES` (revision-gated watchable hot-reload, `#64`) |
| Immutable capability versions (`pbver`) | — | JetStream stream `<P>_CAP_VERSIONS` (`NatsImmutableCapabilityVersionStore`: `MaxMsgsPerSubject = 1`, `DiscardNewPerSubject = true`, `DenyDelete = true`, `DenyPurge = true`, `#77`) |
| Delayed schedules / `UndoWindow` | — | JetStream stream `<P>_SCHEDULES` (`NatsScheduleStore`: ADR-51 `AllowMsgSchedules = true`, `AllowMsgTTL = true`, `Discard = Old`, `#74`) |
| `IArtifactStore` / `IWorkspaceSynchronizer` | `InMemoryArtifactStore` (`AgentSdk.Session`) | Streaming JetStream Object Store `<P>_ARTIFACTS` (`MaxChunkSize = 512 KiB`, `AddLinkAsync`, `git bundle unbundle` + `SleepAsync()` checkpoints, `#70`) |
| `IOAuthRefreshCoordinator` / Leases | `SingleFlightOAuthRefreshCoordinator` | JetStream KV `<P>_LEASES` (`History = 1`, `LimitMarkerTTL = 60s`) + `oauth.unknown.*` latch (`#67`) |
| `IRealtimeBus` / Worker Discovery | Local single-node | Core NATS Pub/Sub + Request/Reply + `NATS.Client.Services` (`agentsdk-worker`, `$SRV.*`, `RemoveEndpointAsync` drain, `#71`) |
| `WorkerRegistry` | Local single-node | JetStream KV `<P>_WORKERS` (`History = 1`, `MaxAge = 30s`, `LimitMarkerTTL = 5m`, dead-worker takeover, `#67`) |

---

## 2. Subject, Stream, KV & Object Store Topology

All subjects are built exclusively through `SubjectRegistry` using a configurable root prefix `<p>` (default **`ag`** / **`AG_`**, overridable via `NatsFabricOptions.SubjectPrefix`).

| Layer | Name / Subject Pattern | NATS Primitive | Purpose & Guarantees |
|---|---|---|---|
| **Session Create / List** | `<p>.session.create`, `<p>.session.list`, `<p>.worker.<wid>.session.create` | Core NATS Request/Reply | Idempotent session creation & fleet discovery |
| **Session Operations** | `<p>.session.<sid>.{attach,page,snapshot,send,answer,control,ack,detach,fork}` | Core NATS Request/Reply | Served by the single worker currently owning `<sid>` |
| **Live Client Fanout** | `<p>.dev.<clientId>.live` | Core NATS Pub/Sub | Volatile `ContentDeltaEvent` + `FlowControlEvent` heartbeats + live durable pushes |
| **Governed Agent Bus** | `<p>.gov.in.<sid>`, `<p>.inbox.<sid>` | Core NATS → JetStream | Only Governor identity may publish into `<p>.inbox.<sid>`; enforces hop/depth/ACL checks |
| **Session Event Journal** | Stream `<P>_EVENTS`, Subject `<p>.ev.<sid>` | JetStream (`Limits`, File) | Contiguous per-subject `seq 1..N`, fenced by `ExpectedLastSubjectSequence` + `Nats-Msg-Id` dedup (`M11.1` `#66`) |
| **Agent Inbox & Status** | Stream `<P>_INBOX`, Subjects `<p>.inbox.<sid>`, `<p>.status.<runId>.<agentSlug>` | JetStream (`Limits`, File) | Durable idempotent prompt/inbox admission & `LastPerSubject` status broadcasts (`M11.3` `#68`) |
| **Human Gates** | Stream `<P>_GATES`, Subject `<p>.gate.<runId>.<interactionId>` | JetStream (`Limits`, File) | `DeliverPolicy.LastPerSubject` replay for late-attaching UIs (`M11.4` `#69`) |
| **Delayed Schedules** | Stream `<P>_SCHEDULES`, Subjects `<p>.sched.<id>`, `<p>.sched.due.<id>` | JetStream (`Limits`, `Discard = Old`, `AllowMsgSchedules`, `AllowMsgTTL`) | ADR-51 `@at` schedules & exact-bytes `UndoWindow` delivery (`M12.2` `#74`) |
| **Immutable Capability Versions** | Stream `<P>_CAP_VERSIONS`, Subject `<p>.capver.<kind>.<sha256>` | JetStream (`Limits`, `MaxMsgsPerSubject = 1`, `DiscardNewPerSubject`, `DenyDelete`, `DenyPurge`) | Content-addressed immutable capability versions (`pbver`, `M12.5` `#77`) |
| **Work Queue** | Stream `<P>_FX`, Subjects `<p>.fx.host.<wid>.<lane>`, `<p>.fx.host.<wid>.<lane>_strict`, `<p>.fx.pool.<profile>.<os>.<harness>.<lane>` | JetStream (`WorkQueue`, File) | Distributed effects (`session_open`, `work`, `verify`, `commit`, `session_close`, `spawn`) and zero-failover strict-host pinning |
| **Run Input Log** | Stream `<P>_RUN_IN`, Subject `<p>.run.in.<runId>` | JetStream (`Limits`, File) | Durable Behavior Tree (`IRunReducer<TState, TInput>`) inputs & `GateVerdict` / `WorkResult` completions |
| **Session Registry** | KV `<P>_SESSIONS` | JetStream KV (CAS) | Owner worker, provider, account affinity, journal epoch, state, `RunId`, workspace metadata |
| **Distributed Leases & Locks** | KV `<P>_LEASES` | JetStream KV (`History = 1`, `LimitMarkerTTL = 60s`) | OAuth refresh mutexes & cross-host distributed leases (`M11.2` `#67`) |
| **Worker Registry** | KV `<P>_WORKERS` | JetStream KV (TTL heartbeat) | Worker ID, OS/arch, installed harnesses + CLI pins, probed `Toolchains` (`dotnet`, `bw`, `git`, `gh`), `HostCapabilities` (e.g., `bw-daemon-socket`), free slots, active accounts |
| **Capabilities Registry** | KV `<P>_CAPABILITIES` | JetStream KV (watchable) | Versioned `AgentPackage` (`dotnet-expert`, `pr-reviewer`), `SkillManifest` (`bitwarden`, `agentskills.io`), and `CanonicalMcpServer` records hot-reloaded by workers |
| **Meta, Locks & Quotas** | KV `<P>_META` | JetStream KV (CAS) | Checkpoints, step ownership (`run.step.<runId>.<nodeId>`), memoized effect results, create keys, worker epochs, per-account quota windows |
| **Artifact Store** | Object Store `<P>_ARTIFACTS` | JetStream Object Store (SHA-256) | Content-addressed skill/plugin archives (pulled & cached on demand by workers), run artifacts (`BRIEF.md`, `PLAN.md`, `FINDINGS.json`), compressed session checkpoints, git bundles |

### 2.1 Optional Known-Node Targeting, Step Ownership & 4-Layer Routing Enrichment (`v0.1.0-preview.4`)

- **Disjoint Strict-Host Routing:** `RoutingMode.StrictHost = 3` routes through `SubjectRegistry.WorkQueueStrictHostSubject(workerId, lane)` (`<p>.fx.host.<wid>.<lane>_strict`) and a dedicated per-worker durable consumer (`fx_strict_<wid>_<lane>`). Because `<P>_FX` uses `StreamRetention.WorkQueue` (disjoint filter subjects required), the single-token `{lane}_strict` suffix remains inside worker JWT `SubscribeAllow` (`ag.fx.host.<wid>.*`) and edge-leaf filters while preventing sibling workers from pulling, rejecting, or burning `MaxDeliver` on work belonging to an offline pinned node.
- **Defense-in-Depth Matching:** `WorkItemMatcher` evaluates `RoutingMode.StrictHost` before `HostAffinity` with `wasAffinityFailover = false` so strict items never fall back to another worker.
- **Step Ownership in `<P>_META`:** `NatsRunStorage`, `NatsRunCoordinator`, and `NatsBehaviorTreeRunCoordinator` expose `RecordStepOwnershipAsync`, `TryGetStepOwnershipAsync`, and `ClearStepOwnershipAsync` storing `NatsRunStepOwnershipRecord` (`RunId`, `NodeId`, `SessionId`, `OwnerWorkerId`, `WorkerEpoch`, `UpdatedAtUtc`) at `run.step.<runId>.<nodeId>`. CAS writes fence stale updates only when `existing.SessionId == sessionId.Value && workerEpoch < existing.WorkerEpoch`.
- **4-Layer Effect → `WorkItem` Enrichment Pipeline:**
  1. `effect.Placement` (`NodePlacementSpec`: `TargetWorkerId`, `StrictTarget`, `PlacementTags`, `RequiredHostCapabilities`).
  2. `AgentPackage` capability defaults from optional `NatsRunCoordinatorOptions.CapabilityRegistry`.
  3. `<P>_META` step-ownership lookup for `resume`/`fork` effects and `CancelAgentEffect` (`CancelAgentWorkPayload.{SessionId, OwnerWorkerId}`).
  4. Optional final `NatsRunCoordinatorOptions.WorkItemEnricher` hook.

### Lost-Ack Recovery on `ExpectLastSequence`
Because JetStream evaluates `ExpectLastSequence` **before** checking the `Nats-Msg-Id` duplicate window, a retry after a dropped network acknowledgement returns `WrongLastSequence` even though the original event actually landed. `NatsSessionJournal.AppendAsync` handles this deterministically: on `WrongLastSequence`, it reads back the journal message at `expectedSeq + 1` and compares its `Nats-Msg-Id`. If equal, it returns the landed sequence as idempotent success; otherwise, it fails closed with `SessionConflictException` (split-brain guard).

### Operational JetStream Invariants (Verified NATS Pitfalls)
1. **Explicit `DuplicatesWindow` everywhere:** JetStream defaults `duplicate_window` to `0` on sourced/aggregated streams — always set `DuplicatesWindow > 0` explicitly on every `StreamSpec`.
2. **Explicit `10s AckProgress` timer loop:** No major NATS SDK (`nats.go`, `NATS.Net`, `async-nats`) automatically sends `AckProgress` heartbeats for long-running handlers. `AgentSdk.Worker` runs a dedicated timer extending the `30s AckWait` lease every `10s` while the child CLI process is alive.
3. **Poison-message advisory handling (no stalled ack floor):** Messages exhausting `MaxDeliver` remain in the stream unless explicitly handled. Workers subscribe to `$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES`, emit an escalation event, and `Term` the poison item so healthy queues never stall.
4. **W3C `traceparent`, `tracestate` & `baggage` propagation:** `NatsTracePropagator` (`Inject`, `TryExtractContext`, `ExtractBaggage`, `StartConsumerActivity`) propagates W3C trace context and baggage across Core NATS and JetStream hops on `NATS.Net 3.4.1`, complemented by `AgentSdkDiagnostics.ApplyOtelChildEnvironment` for child CLI subprocesses.
5. **Auth Callout best practice (NativeAOT-safe):** `NatsAuthCalloutService` + `NatsScopedUserIssuer` pair Operator Mode JWT/NKeys (`NATS.NKeys` `KeyPair.Open`/`Seal` + `NATS.Jwt` short-lived 5–15m JWTs) with zero-reflection claim decoding via `NatsJsonContext` (`AuthCalloutRequestClaims` / `AuthCalloutUserClaims`, avoiding reflection-based `NatsJwt.DecodeClaims<T>`), silently dropping malformed, invalid-XKey, unauthorized, or undecryptable (`NKeysException`) requests without replying.
6. **Admission, circuit-breaker & holder integration (`M5` / `M6`):** `AgentSdk.Worker` pull loops consult `IHostAdmissionController` and `ICrashLoopBreaker` before fetching new work (pausing fetches instead of burning `MAX_DELIVERIES` when RAM/disk or provider breakers trip), and compose `SandboxedProcessHost` + `HolderProcessHost` (`TryReattachAsync`) for zero-dropped-turn rolling worker restarts.
7. **Fleet-wide account pool & refresh CAS (`M5.5` → `M7` → `M11.2` `#67`):** `AgentSdk.Nats` backs `IAccountPool` quota/cooldown state (`<P>_META` keys such as `quota.<provider>.<accountId>` with absolute UTC `BlockedUntilUtc` updated via monotonic CAS + reactive `WatchAsync("quota.>")` with `OnNoData => false`) and `IOAuthRefreshCoordinator` distributed locks in `<P>_LEASES` (`History = 1`, `LimitMarkerTTL = 60s`, renewed via `JetStreamContext.TryPublishAsync` with `Nats-TTL >= 1s`) + permanent `oauth.unknown.*` fail-closed latches so Workers 2–N adopt cooldowns/rotations immediately without replay revocations.
8. **`nats-server 2.15.1`, Single `<P>_EVENTS` Stream & Consumer Safety (`M10.6` `#64`, `M11.1` `#66`):** CI and `NatsBrokerFixture` run pinned `nats-server 2.15.1` (with explicit `MaxConsumers` on every `StreamSpec` for the `v2.15` default cap of `1000`). All session journals share one `<P>_EVENTS` stream (`ExpectedLastSubjectSequence`, `OrderedConsumer` `FilterSubjects`, `LastBySubj`/`NextBySubj`), `ReadRangeAsync` cleans up ephemeral consumers, `NatsCapabilityRegistry` watches are gated by `entry.Revision > lastRev`, `NackWithDelayAsync` passes `AckOpts.NakDelay`, `Overflow` host-affinity consumers are configured, and `NatsSessionCreateRequest` maintains full bidirectional parity with `AgentSessionOptions` (enforced by `PublicContractGuardrailTests`).
9. **NativeAOT DI & `NATS.Client.Services` (`M11.6` `#71`):** Prefer AOT-safe `NATS.Client.Hosting` `AddNats(...)` (or an explicit source-generated `INatsSerializerRegistry`) over `AddNatsClient` (whose default reflection `NatsJsonSerializer<T>` fails at runtime under `PublishAot=true`). Expose heterogeneous workers via `NATS.Client.Services` (`NatsSvcConfig("agentsdk-worker", version)`, `UseQueueGroup = false`, `$SRV.{PING|INFO|STATS}`, `RemoveEndpointAsync` on `BeginDrain()`), and tunnel remote MCP over Core NATS (see [05-worker-mcp-collaboration-bus.md](05-worker-mcp-collaboration-bus.md)).
10. **Durable Scheduling, Reconnects & Immutable Capability Versions (`M12.2` `#74`, `M12.5` `#77`):** `NatsScheduleStore` provisions `<P>_SCHEDULES` (`Limits`, `Discard = StreamDiscard.Old`, `AllowMsgSchedules = true`, `AllowMsgTTL = true`) with raw `@at`/cron headers (`Nats-Schedule`, `Nats-Schedule-Target` pointing to distinct same-stream `ScheduleTargetSubject` `<p>.sched.due.<id>`, `Nats-Schedule-TTL`) for ADR-51 delayed delivery and exact-bytes `UndoWindow`. `SupervisedNatsSubscriptionLoop` provides exponential-backoff reconnect/re-hydrate loops; `NatsAgentSession` deduplicates live envelopes by monotonic sequence and bounded `Nats-Msg-Id` ring; `NatsImmutableCapabilityVersionStore` enforces `pbver` immutability (`MaxMsgsPerSubject = 1`, `DiscardNewPerSubject = true`, `DenyDelete`/`DenyPurge`, idempotent `ack.Duplicate`); and `NatsTopologyHealthValidator` enforces `compression: off`, `write_deadline: "120s"`, `sync_interval: always`, and `Active` source/mirror health checks.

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

- **Default:** `SystemTextJsonAgentSerializer` using `[JsonSerializable]` source-generated `JsonSerializerContext` with context-first `SerializeHandler` dispatch and a pooled `[ThreadStatic] Utf8JsonWriter` (AOT/trim-safe, zero reflection, unknown-field tolerant for rolling upgrades). `NatsSerializerFactory.CreateDefault()` delegates directly to `new SystemTextJsonAgentSerializer(NatsJsonContext.Default, AgentSdkJsonContext.Default)` without extra converter registration.
- **Typed Work-Queue Payloads:** `AgentSdk.WorkQueue.Payloads.WorkItemPayloadSerializer` (`WorkQueueJsonContext`) defines 11 typed `sealed record` payloads (`SpawnAgentWorkPayload`, `CancelAgentWorkPayload`, `EvaluateGateWorkPayload`, `ParkForHumanWorkPayload`, `EscalateWorkPayload`, `CompleteRunWorkPayload`, `SubagentSpawnWorkPayload`, `SubagentForkWorkPayload`, `SubagentBarrierWakeWorkPayload`, `WakeInboxWorkPayload`, `ResolveInteractionWorkPayload`) dispatched directly into `AgentWorkItemExecutor(TypedWorkItemHandlers, ...)`.
- **Optional Interop *(M9.1, `#22` — Implemented & Tested)*:** `AgentSdk.Serialization.Protobuf` provides `ProtobufAgentSerializer` (`ContentType`: `application/x-protobuf`) implementing `IAgentSerializer` for **`agentsdk.session.v1`** (`Protos/agentsdk/session/v1/session.proto`) and **`agentsdk.effect.v1`** (`Protos/agentsdk/effect/v1/effect.proto`), allowing `.NET` clients and workers to interoperate directly with Go, Rust, Swift, or TypeScript services over NATS. Both `.proto` contracts are packed under `protos/` in the NuGet package.
- Every NATS message carries `Content-Type` and `X-AgentSdk-Schema` headers so mixed-version readers fail gracefully or skip unknown variants.

---

## 5. Multi-Host Topology, Profiles & Workspace Transport

### 5.1 NATS Operator Mode, Auth Callout & Environment Isolation *(M12.6, `#78`)*
- Each environment/profile (e.g., `prod`, `staging`, `personal`) is an isolated **NATS account** with scoped signing keys per role (`gateway`, `worker`, `governor`, `client`).
- An optional .NET Auth Callout service on `$SYS.REQ.USER.AUTH` (`NATS.NKeys` `KeyPair.Open`/`Seal` + `NATS.Jwt` short-lived 5–15m JWTs, silently dropping unauthorized requests; zero-reflection JWT claim decoding via `NatsJsonContext` using `AuthCalloutRequestClaims` / `AuthCalloutUserClaims` — avoiding reflection-based `NatsJwt.DecodeClaims<T>` — verified under `PublishAot=true`) restricts each worker strictly to its own `ev`/`worker`/`fx.host`/`fx.pool`/read-only `CAPABILITIES` subjects.
- Only the `governor` signing key holds publish permission to `<p>.inbox.<sid>`, guaranteeing agents cannot spoof each other or bypass hop limits.

### 5.2 Edge Resilience (Leaf Nodes, `JetStreamDomain` & ADR-60) *(M10.6 `#64`, M12.6 `#78`)*
- Intermittent hosts (e.g., macOS hardware workers for Xcode/Swift builds) connect to the central NATS hub as **leaf nodes** with `jetstream { domain: edge_<wid> }`, `compression: off`, `write_deadline: "120s"`, `ping_interval: "15s"`, and `Active` health checks on sources/mirrors.
- `NatsFabricProvisioner` supports `JetStreamDomain`/`JsApiPrefix` and **skip-primary** mode on edge nodes so leaves mirror `<P>_CAPABILITIES` (`NatsKVConfig.Mirror`) and `<P>_ARTIFACTS` (`StreamConfig.Mirror`) using leaf-scoped bucket names (e.g., `<P>_ARTIFACTS_<NODE>`) to avoid hub/leaf Object Store shadow-copy corruption, plus ADR-60 `WorkQueue` mirroring/sourcing (`nats-server v2.14+`) and server-side canary `mappings`.
- Long-running cloud/on-prem work never runs solely on a laptop; if a leaf disconnects mid-session, core factory runs keep progressing on server workers and the client catches up cleanly via `AttachRequest(afterSeq, epoch)`.

### 5.3 Multi-Host Workspace Transport
- **Same host (`Warm`, `Resume`, `Fork`):** Isolated per-session git clone borrowing from a local read-only git object mirror (fast, zero network copy, hard file boundary vs linked worktrees).
- **Cross-host handoff (`Implement` on Host A → `Review` / macOS build on Host B, `M11.5` `#70`):**
  - Tracked code + dirty state moves via streaming `IWorkspaceSynchronizer` (`git bundle create`/`verify`, `tracked.patch`, capped symlink-free `untracked.zip` with APFS case-collision guard) uploaded to `<P>_ARTIFACTS` (`MaxChunkSize = 512 KiB`, `AddLinkAsync` aliases) and restored via `SafeGitWorkspaceCloner.ApplyVerifiedBundleAsync` (`git bundle unbundle`, preserving `protocol.file.allow=never`).
  - Non-git context (`BRIEF.md`, `PLAN.md`, `FINDINGS.json`, review reports) moves exclusively via `<P>_ARTIFACTS`.
  - Session transcript checkpoints (for deliberate cross-host migration on `SleepAsync()`) are compressed, credential-stripped, and SHA-256 verified at `ckpt.<sid>.<agentEpoch>.<sha256>` with `ckpt.latest.<sid>` alias, remapping `<encoded-cwd>` for `claude`/`grok`. For Antigravity (`agy 1.6.3`), M0 `P-04` `[CONFIRMED]` that the minimal cross-host checkpoint is the single SQLite file **`conversations/<sessionId>.db`** (restores via `session/load` with 2 replay updates or `session/resume` with 0 replay updates).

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
