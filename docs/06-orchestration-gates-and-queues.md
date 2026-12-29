# 06 · Orchestration, Stage Gates, Subagents & Work Queues

These four primitives form the spine of the distributed software factory. All four are **100% NATS-free** in Ring 1 (verified in-memory in milliseconds) and scale across arbitrary hosts when `AgentSdk.Nats` (**M7 / M11 / M12**) is plugged in.

For canonical `AgentPackage`, `SkillPackage`, and `ToolchainSpec` definitions used by subagents and work-queue placement, see [04-universal-agents-skills-mcp-and-tooling.md](04-universal-agents-skills-mcp-and-tooling.md). For the MCP tools agents call to interact with these primitives, see [05-worker-mcp-collaboration-bus.md](05-worker-mcp-collaboration-bus.md).

---

## 1. Subagent Architecture & Governance (`IAgentGovernor`)

Unmanaged CLI subagents inherit expensive frontier models by default, disappear into opaque local loops, and cannot cross hosts or vendors. **AgentSDK.NET** splits subagents into two explicit tiers:

- **Tier A — Local In-Harness Scouts (Disabled or Capped):** Disabled by default (`--no-subagents` / disallowed `Task` tool) so delegation is observable and governed on the fabric. May be explicitly enabled per `AgentPackage` strictly for cheap read-only exploration.
- **Tier B — Fabric Subagents (MCP → WorkQueue → Any Model, Any Host):**
  - `spawn_subagent`: fresh child run for any canonical `AgentPackage` (e.g., `dotnet-expert`, `pr-reviewer`) on any worker matching `PlacementTags` and `RequiredToolchains`.
  - `fork_subagent`: native same-vendor **`Fork`** on parent's `AccountId` (shares warm prompt cache across parallel branches).
  - `spawn_parallel`: fans out N children concurrently and hibernates the parent (`WaitingExternal` → `0 MB RAM`) until `All` or `Quorum` join completes.

### Code-Enforced Governor Bounds (`IAgentGovernor`)

```csharp
namespace AgentSdk.WorkQueue.Governance;

public sealed record GovernedEnvelope(
    string MessageId,
    RunId RootRunId,
    SessionId FromSession,
    string FromAgentSlug,
    SessionId ToSession,
    string ToAgentSlug,
    int Depth,
    int HopCount,
    decimal RemainingBudgetUsd,
    string Content,
    DateTimeOffset StampedAtUtc);

public sealed record GovernanceDecision(bool Allowed, string? DenialReason = null);

public interface IAgentGovernor
{
    GovernanceDecision AuthorizeMessage(GovernedEnvelope envelope, AgentPackage sender);
    GovernanceDecision AuthorizeSpawn(
        SessionId parent,
        AgentPackage parentAgent,
        AgentPackage targetAgent,
        int currentDepth,
        int activeFanOut,
        decimal requestedBudgetUsd);
}
```

Every worker enforces (implemented by `AgentGovernor` and `RunTreeCoordinator` in `AgentSdk.WorkQueue.Governance`):
1. **`MaxDepth` & `MaxFanOut`:** Stops runaway recursion and fork explosions.
2. **Hop budgets:** Only a human reply or an explicit Behavior Tree stage transition resets `HopCount`.
3. **Unforgeable provenance:** Sender identity (`FromSession`, `FromAgentSlug`) is stamped by the worker/NATS identity — never parsed from LLM-generated `[from @...]` text.
4. **Budget carving:** Child runs draw from the parent `RootRunId`'s remaining USD/turn budget.
5. **Cascading tree cancellation:** Aborting or parking a parent run cancels/parks every live descendant across all hosts (via `<p>.run.cancel.<sid>` broadcast when distributed).
6. **Shared atomic ledger & proposal-first defaults *(M11.4 `#69`, M12.4 `#76`)*:** `IGovernanceLedger` persists `RemainingBudgetUsd`, `SpentTurns`, `MaxDepth`, `MaxFanOut`, `ActiveChildrenByParent`, and `HopCountBySession` locally in memory or atomically across hosts in `<P>_META` (`gov.run.<rootRunId>` CAS). Autonomous modes (`AutoApprove`, `AskOnRiskTrigger`) require explicit proposal-first opt-in, `ResetHopCountForStageOrHuman` checks caller authorization, and `AllowedPeerSlugs` defaults to deny-all when unconfigured.

---

## 2. Compositional Behavior Tree Orchestration (`AgentSdk.BehaviorTree`)

Pure, deterministic Behavior Tree composite engine with a bundled Roslyn source generator — **zero I/O, zero NATS, zero timers inside the reducer**:

```csharp
namespace AgentSdk.BehaviorTree;

public interface IRunReducer<TState, TInput>
{
    string FlowId { get; }
    string FlowVersion { get; }
    string FlowHash { get; }

    (TState State, IReadOnlyList<BehaviorEffect> Effects) Start(
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null);

    BehaviorStepResult<TState> Step(TState currentState, TInput input);
    string SerializeState(TState state);
    TState DeserializeState(string json);
    string SerializeInput(TInput input);
    TInput DeserializeInput(string json);
}

public interface IBehaviorTreeEngine
{
    IBehaviorFlow Compile(BehaviorTreeDefinition definition);

    (BehaviorState State, IReadOnlyList<BehaviorEffect> Effects) Start(
        BehaviorTreeDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null);

    BehaviorStepResult<BehaviorState> Step(
        BehaviorTreeDefinition definition,
        BehaviorState currentState,
        BehaviorInput input);

    ChoiceEvaluationResult EvaluateChoice(
        BehaviorTreeDefinition definition,
        BehaviorState currentState,
        BehaviorInput input);

    IReadOnlyList<string> GetLegalCues(
        BehaviorTreeDefinition definition,
        BehaviorState currentState);
}
```

> **Current implementation:** `BehaviorTreeEngine`, `BehaviorTreeValidator`, `BehaviorJsonSerializer`, `BehaviorTreeRenderer`, `MermaidBehaviorTreeExporter`, `SoftwareFactoryFlows`, `Bt` fluent builder, and the bundled `AgentSdk.BehaviorTree.SourceGenerator` (`[GeneratedBehaviorTree]`) are implemented in `src/AgentSdk.BehaviorTree/` and `gen/AgentSdk.BehaviorTree.SourceGenerator/`.

### Why Behavior Tree Composites + Source Generation (Replacing Raw Statecharts)
See [ADR 0002](adr/0002-behavior-tree-composites-and-source-generation.md) for the full first-principles comparison and benchmark data:
- **AI-authorable composites (`Select`, `Fallback`, `Sequence`, `Parallel`, `Agent`, `Gate`, `Await`, `Rule`, `Use`, `Directive`):** Eliminates cross-product state explosions, implicit global interrupt wiring, and dangling transitions.
- **Compositional workspace-mutation taint & gate-dominance verifier (`BehaviorTreeValidator.Validate`):** Statically verifies structural soundness, bounded retry/tick limits, and guarantees that any `MutatesWorkspace` agent taints prior verification gates before `Ship`/`Done` without slow BFS state explosion.
- **Zero-alloc NativeAOT source generation (`[GeneratedBehaviorTree]`):** Emits a compile-time verified `GeneratedState` struct (`IEquatable<GeneratedState>`, reordered fields, `ref MutableState` helpers), `StartStruct`, `StepStruct`, `CueId`, `Blueprint`, and `IRunReducer<GeneratedState, BehaviorInput>` (`0 B` allocated per 21-event fold). Dynamic `BehaviorTreeEngine` uses `readonly record struct` `BehaviorStepResult<TState>` / `ActiveLeafCursor`, Copy-on-Write `ref struct StepContext`, pre-indexed `CompiledScopeNode`, and pre-compiled postfix guards (`3.74 µs` / `12.90 KB` per 21-event fold — **3.39× faster** and **5.74× less allocated** than baseline); `BehaviorTreeJsonContext` keeps `Options.Converters.Count == 0` for STJ `SerializeHandler` fast paths, and `GovernanceAuthToken.TryVerify` runs zero-alloc via bounded `stackalloc` + `HMACSHA256.TryHashData`.

### Software Factory Macro + Micro Spine

```mermaid
flowchart TD
    Root["SelectNode (Global Reflexes: PARK / RESUME / ABORT / ESCALATE)"] --> Pipeline["SequenceNode: Issue-to-PR Pipeline"]
    Pipeline --> Intake["AgentNode: triage-agent (triage.ready)"]
    Intake --> Plan["AgentNode: planner-agent (plan.submitted)"]
    Plan --> PlanGate["GateNode: PlanGate (bounded retry)"]
    PlanGate --> Impl["AgentNode: dotnet-expert (MutatesWorkspace=true)"]
    Impl --> Verify["GateNode: TaskVerifyGate (clears taint on pass)"]
    Verify --> Review["ParallelNode (Join=All): CodeReview + SecurityAudit"]
    Review --> ShipGate["AwaitNode: ShipGate (HumanApprovalStageGate)"]
    ShipGate --> Ship["AgentNode: release-agent (RequiresGates: TaskVerifyGate)"]
    Ship --> Done(["CompleteRunEffect"])
```

### Core Behavior Tree Features
1. **Composites & Short-Circuit Parallel Cancellation:** Concurrent `CodeReview` + `SecurityAudit` run inside `ParallelNode` (`All`, `Any`, or `Quorum`). On failure or early win, the engine emits `CancelAgentEffect` (`fx.cancel_agent`) to cancel remaining sibling leaves immediately.
2. **Global Reflexes & Yield-and-Hibernate (`PARK` / `RESUME` / `ABORT` / `ESCALATE`):** Leading `RuleNode` branches on a root `SelectNode` intercept global controls from any active leaf, capturing active cursor(s) and resuming cleanly at `0 MB` RAM.
3. **Guarded model decisions (`choose_branch`):** Agents inside a leaf can propose a cue via MCP; failed guards reject in-turn with `{ accepted: false, guardError, legalCues }`.
4. **Canonical Blueprints & Mermaid Export:** `BehaviorTreeRenderer.Render` produces a readable top-to-bottom Unicode review blueprint; `MermaidBehaviorTreeExporter.Export` generates diagrams.
5. **Externalized `RunBrief` & `BehaviorState`:** Stored outside every LLM transcript so compacting or replacing an orchestrator session never loses requirements, IDs, or progress.
6. **Compositional Static Verifier (CI Gate):** `BehaviorTreeValidator.Validate` checks structural integrity, cycle/retry bounds, `MaxTickStepBound`, workspace-mutation taint propagation, and gate dominance before deployment.
7. **Leaderless Multi-Host Execution:**
   - Both dynamic `BehaviorTreeEngine` flows and compile-time `[GeneratedBehaviorTree]` struct flows implement `IRunReducer<TState, TInput>` (carrying `FlowId`, `FlowVersion`, and canonical SHA-256 `FlowHash` to fail closed on replay drift).
   - `[GeneratedBehaviorTree]` struct flows lower supported guard expressions to inline C# (with conditional `ulong PresentArtifacts` bitmask tracking and `StepStruct(in GeneratedState, BehaviorInput)`).
   - In distributed fleets, `NatsRunCoordinator<TState, TInput>` folds `<P>_RUN_IN` via OCC (`ExpectedLastSubjectSequence` + optional `run.snap.<runId>` checkpoint in `<P>_META`), emitting effects with deterministic `IdempotencyKey = fx-{runId}-{seq}-{i}` executed by the built-in `AgentWorkItemExecutor` (`TypedWorkItemHandlers` backed by source-generated `WorkItemPayloadSerializer` / `WorkQueueJsonContext`, zero `JsonDocument.Parse`) covering `fx.spawn_agent`, `fx.cancel_agent`, `fx.evaluate_gate`, `fx.park_for_human`/`escalate`/`complete_run`, `subagent.spawn`/`fork`, and `session.wake_inbox`/`resolve_interaction`.
8. **Optional Step-Level Node Placement (`NodePlacementSpec`, `v0.1.0-preview.4`):**
   - `AgentNode` and `GateNode` (`Bt.Agent` / `Bt.Gate`) accept an optional `NodePlacementSpec` (`TargetWorkerId`, `StrictTarget`, `PlacementTags`, `RequiredHostCapabilities`), propagated onto `SpawnAgentEffect` and `EvaluateGateEffect` in both the dynamic runtime (`CompiledBehaviorProgram` / `BehaviorTreeEngine`) and `[GeneratedBehaviorTree]`.
   - `BehaviorTreeValidator` and the Roslyn source generator enforce rule **`AGBT012`** (validating `TargetWorkerId` and rejecting `StrictTarget = true` without a target worker).

---

## 3. Stage Gates (`AgentSdk.StageGates`)

**Core rule:** Agents never grade their own homework. Stage exits execute outside the builder agent process through composable `IStageGate` implementations.

```csharp
namespace AgentSdk.StageGates;

public enum GateStatus { Passed = 1, FailedRetryable = 2, FailedTerminal = 3, AwaitingHuman = 4 }

public sealed record GateFinding(
    string Check,
    string Severity, // "error", "warning"
    string? Path,
    int? Line,
    string Message);

public sealed record GateVerdict(
    string GateName,
    GateStatus Status,
    IReadOnlyList<GateFinding> Findings,
    long DurationMs,
    string? Summary = null);

public interface IStageGate
{
    string Name { get; }
    Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default);
}
```

### Standard Built-In Gates
1. **Deterministic Build / Test / Lint Gate (0 tokens):** Executes pinned build/test commands against the candidate commit in an isolated tool workspace; parses compiler/test failures into structured `GateFinding[]`.
2. **Diff, Protected-Path, Secret & Test-Integrity Ratchet Gate:** Blocks modifications to `ProtectedPaths`, detects secret patterns, prevents suppression-comment growth, and rejects deleted or unconditionally skipped tests.
3. **Artifact & JSON Schema Gate:** Validates required structured outputs (`PLAN.md`, `TaskDAG`, `ReviewVerdict`, `FINDINGS.json`) exist in `IArtifactStore` and match their JSON Schema.
4. **Adversarial Cross-Model Review Gate:** Enforces `Reviewer.Provider != Builder.Provider` (e.g., Claude Opus or Antigravity runs `pr-reviewer` against Grok's diff) in a fresh read-only session handed only `BRIEF.md` + `PLAN.md` + `git diff` — zero sunk-cost bias.
5. **Risk-Triggered Human Gate:** Configurable per workflow/repo:
   - `AlwaysAsk` — always parks (`0 MB RAM`) for human sign-off.
   - `AskOnRiskTrigger` — auto-approves routine low-risk diffs, but escalates if `git diff` touches migrations, auth, secrets, or exceeds configured file/line thresholds.
   - `UndoWindow(TimeSpan)` — delays irreversible `Ship` actions so a human can cancel within e.g. 60 seconds.
   - `AutoApprove` — enabled explicitly only after a workflow earns measured confidence.

> **Current implementation (M8, `#35` & `#37` — Implemented & Tested):** `CommandStageGate`, `DiffRatchetStageGate`, `ArtifactSchemaStageGate`, `CrossModelReviewStageGate`, `HumanApprovalStageGate`, and `CompositeStageGate` are implemented in `src/AgentSdk.StageGates/`. `ArtifactSchemaStageGate` validates Draft 2020-12 schemas via `Corvus.Text.Json.Validator 5.8.15` (`JsonSchemaEvaluator.Compile` with `JsonSchemaCodeGeneration.Disabled` — collision-free across `$id`-less schemas and NativeAOT-safe), `CrossModelReviewStageGate` exports `ReviewVerdictSchemaJson` via BCL `System.Text.Json.Schema.JsonSchemaExporter` (`StageGatesJsonContext.Default.ReviewVerdict`), `DiffRatchetStageGate` and `HumanApprovalStageGate` share streaming `UnifiedDiffScanner`, and `GlobMatcher` delegates to `AgentSdk.Capabilities.Tools.PathGlobMatcher` (`Microsoft.Extensions.FileSystemGlobbing 11.0.1`).
>
> **Implemented M10 & M12 Gate Hardening (`#63`, `#74`, `#75`, `#78`):**
> - `CommandStageGate` (`#63`): structured `TRX`/MTP/`go test -json` parsing requiring `executed > 0`, surfacing skipped suites, and failing closed on output truncation (>4 MiB).
> - `DiffRatchetStageGate` (`#63`): fails closed on empty `CandidateDiffText`, enforces language-aware **BLOCK** test-integrity rules (`unconditional skip`, `test-moved-out`, `assert-nothing`, `mock-replaces-unit`), per-file/per-family suppression ratchets (`#pragma`, `<NoWarn>`, `as unknown as`, `#nosec`, `gitleaks:allow`), and `.gitattributes` `-diff`/`binary` checks.
> - `CrossModelReviewStageGate` (`#63`): fails closed on missing `BRIEF.md`/`PLAN.md`/diff and enforces read-only tool policy strictly in code.
> - `LockfileAdmissionStageGate` & exact-bytes `UndoWindow` (`#74`): scans 8 lockfile formats (`Directory.Packages.props`, `packages.lock.json`, `package-lock.json`, `pnpm-lock.yaml`, `Cargo.lock`, `go.sum`, `poetry.lock`, `uv.lock`) with metadata-based classification (`DENY` missing/security-holder/floating/integrity-removed/unapproved URL, `HOLD` `<7d`, `REVIEW` `<90d`/install-scripts/Levenshtein + adjacent-transposition typosquat, private-mirror routing), expands `RiskTriggerPolicy.RiskyPathGlobs`, and backs SHA-256-verified `UndoWindowRecord` bytes with ADR-51 `NatsScheduleStore` (`AllowMsgSchedules` + `AllowMsgTTL` + `ScheduleTargetSubject`).
> - Optional in-loop `PreToolUse` / `PostToolUse` / `PostToolBatch` hook shim (`#75`): `UnixSocketToolHookShim` (sub-20ms `AF_UNIX` socket file-hash tamper + `<=3s` check) and `ClaudeHookConfigBuilder` opt-in stanzas (kernel sandboxes + `StageGate`s remain the hard boundary).
> - Hierarchical triage classifier (`#78`): `HierarchicalTriageClassifier` enforces code-owned confidence thresholds (`>0.8` `Accept`, `0.2..0.8` `UnknownEscalate`, `<0.2` `Absent`), option-order bias checks, and `SecretRedactor` scrubbing.

### Circuit-Broken Retry Loop
- `FailedRetryable(findings)` wakes/continues the **same builder session** (`Warm` or `Resume` → warm prompt cache) with exact structured `GateFinding[]` — never raw 5,000-line log dumps.
- Once `RetryCount >= MaxGateRetries` or `RemainingBudget <= 0`, the Behavior Tree counter/budget guard transitions deterministically to **`Escalate`** (`EscalateEffect`) instead of looping silently.

---

## 4. Work Queues (`AgentSdk.WorkQueue`)

Designed to execute the exact same `WorkItem` contract over `InMemoryWorkQueue` (implemented in `src/AgentSdk.WorkQueue/`) or JetStream `WorkQueue` (`AgentSdk.Nats`, implemented in **M7/M11**).

### 4.1 Three-Tier Routing: Strict Pin vs. Host Affinity vs. Capability Pool

| Routing Tier | Subject / Queue Pattern | Used For | Failover Behavior |
|---|---|---|---|
| **Strict-Host Queue** (`RoutingMode.StrictHost = 3`) | `fx.host.<workerId>.<lane>_strict` (per-worker durable `fx_strict_<workerId>_<lane>`) | Steps pinned with `NodePlacementSpec.StrictTarget = true` (e.g., macOS code-signing, hardware-bound tools) | **Zero failover** even after heartbeat expiry. Disjoint single-token suffix keeps pinned items isolated from `fx_workers_<lane>` so offline workers never burn `MaxDeliver` retries. |
| **Host-Affinity Queue** (`RoutingMode.HostAffinity`) | `fx.host.<workerId>.<lane>` | `Resume`, `Verify`-after-`Implement`, same-host `Fork` (where local git clone + warm vendor cache live) | If target worker's KV heartbeat expires, dispatcher restores checkpoint from `IArtifactStore` (for Antigravity `agy 1.6.3`, the single SQLite file `conversations/<sessionId>.db` verified in `P-04`) and re-routes to matching pool queue. |
| **Capability-Pool Queue** (`RoutingMode.CapabilityPool`) | `fx.pool.<profile>.<os>.<harness>.<lane>` | New tasks, fresh subagents, cross-model reviews | Any healthy worker matching `PlacementTags`, **`RequiredToolchains`**, **`RequiredHostCapabilities`** (e.g., `bw-daemon-socket`), free concurrency slots, and un-throttled `AccountId` pulls the item. |

`CancelAgentWorkPayload` also carries optional `SessionId` and `OwnerWorkerId` metadata populated from `<P>_META` step ownership so cancellation effects target the owning host cleanly.

### 4.2 Priority, Anti-Deadlock & `<5m` Fork Cache Lanes
- **`p0` (Interactive):** Live human chats, interrupts, human-gate resumes — never starved behind batch factory runs.
- **`p1` (In-Flight, Subagents & Warm Forks):** Active child tasks, stage-gate retries, review fan-outs, and **forked subagents**.
  - **Deadlock-freedom guarantee:** Because parents executing `await_subagents` or `ask_human` **Yield-and-Hibernate** (`0 MB RAM` and release their worker execution slot!), 10 parents waiting on 30 children never deadlock a 10-slot worker pool.
  - **Fork `<5m` cache-window priority:** On Claude Code, forks and subagents use a **`5m` prompt-cache TTL** (vs `1h` for main sessions). Forked work items stamp `CacheWarmUntilUtc = parentLastTurnUtc + 4m30s` and jump to the front of `p1` with sticky host/account affinity so children hit the warm cache before expiry.
- **`p2` (Batch Factory):** New backlog issues and scheduled sweeps, admission-controlled by global WIP limits.

### 4.3 Leases, Idempotency & Quota Backoff
- **Short lease + heartbeats:** `AckWait = 30s` with worker **`AckProgress` heartbeats every 10s** while the child CLI is alive. A crashed VM triggers redelivery in ~30 seconds even on 20-minute turns.
- **Idempotency & result memoization:** Key `<runId>:<stage>:<attempt>` serves as `Nats-Msg-Id` and caches finished `WorkResult`s in KV so network-blip redeliveries never re-run a completed turn.
- **Quota-aware pulling:** When an account emits `QuotaObservedEvent(status: "rejected", resetsAtUtc)`, workers pause pulling items pinned to that account (or shift to an alternate account / cross-provider fallback from `AgentPackage.Model.FallbackOrder`).
- **Dead-letter escalation:** Items exhausting `MaxDeliver` emit a poison-message advisory routed straight to `EscalatedToHuman` (never silently dropped, and never blocking healthy items).

---

## 5. Multi-Account Quota Pool & Failover (`IAccountPool`, *M5.5*)

`InMemoryAccountPool` (`AgentSdk.Session.Accounts`) schedules provider accounts per launch without mutating host-global state:

- **Decoupled quota snapshot vs. absolute UTC cooldowns:**
  - `AccountQuotaSnapshot` (`FiveHourUtilization`, `FiveHourResetsAtUtc`, `SevenDayUtilization`, `SevenDayResetsAtUtc`, `Status`, `ObservedAtUtc`) is **replaced atomically** on every trusted `QuotaObservedEvent` (never attributed from CWD or heuristic guesses).
  - `AccountCooldownState` (`BlockedUntilUtc`, `Reason`, `BackoffLevel`) always stores **absolute UTC `DateTimeOffset`**, never monotonic timers (which freeze across host sleep or container pauses).
- **Reset-aware selection & identity-cursor round-robin:**
  - Effective utilization treats expired windows (`nowUtc >= resetsAtUtc`) as `0.0`.
  - Filters accounts matching `Status == Ready`, unexpired cooldowns, effective `5h`/`7d` utilization `< SoftUtilizationThreshold` (default `0.80`), and optional `MaxConcurrentSessionsPerAccount`.
  - Breaks ties with an **identity cursor** (`_lastPickedAccountId`, never `% count` over a dynamically shrinking candidate list), optional `ResetRecoveryJitterMax` to avoid reset-window thundering herds, and **in-flight launch reservations** (`InFlightLaunchReservationTimeout`) so burst spawns spread evenly before the first API response returns.
- **Sticky affinity & pre-output boundary failover:**
  - `Resume` and `Fork` preserve the parent's `AccountId` by default to keep `1h`/`5m` prompt caches warm.
  - **Pre-output boundary rule** (opt-in via `AgentSessionOptions.AllowPreOutputAccountFailover`): if a `QuotaObservedEvent("rejected")` arrives *before* any content delta, transcript item, or interaction request is emitted for the active turn, `SessionRuntime` closes the exhausted process, acquires a healthy fallback account, and transparently replays the prompt. Once any output has been emitted, it never silently replays mid-turn (surfaces `TurnOutcome.QuotaLimit` and parks).
  - **Resume cooldown switch** (opt-in via `AgentSessionOptions.AllowAccountSwitchOnResume`): if a resumed session's sticky account is cooling down, switches to a healthy sibling account and sets `HarnessStartSpec.AllowAccountSwitchOnResume = true` (mapping to `--allow-account-switch` on Claude).
- **Bounded-cardinality telemetry:** `agentsdk.account_pool.selections` and `agentsdk.account_pool.failovers` tag only `gen_ai.provider.name`, `account.pool.outcome`, and `account.failover.reason` — never raw `AccountId` or email addresses.
