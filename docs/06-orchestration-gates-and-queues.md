# 06 · Orchestration, Stage Gates, Subagents & Work Queues

These four primitives form the spine of the distributed software factory. All four are **100% NATS-free** in Ring 1 (verified in-memory in milliseconds) and scale across arbitrary hosts when `AgentSdk.Nats` (**M5, `#18`–`#21`**) is plugged in.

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
2. **Hop budgets:** Only a human reply or an explicit statechart stage transition resets `HopCount`.
3. **Unforgeable provenance:** Sender identity (`FromSession`, `FromAgentSlug`) is stamped by the worker/NATS identity — never parsed from LLM-generated `[from @...]` text.
4. **Budget carving:** Child runs draw from the parent `RootRunId`'s remaining USD/turn budget.
5. **Cascading tree cancellation:** Aborting or parking a parent run cancels/parks every live descendant across all hosts (via `<p>.run.cancel.<sid>` broadcast when distributed).
6. **Shared atomic ledger & proposal-first defaults *(M11.4 `#69`, M12.4 `#76`)*:** `IGovernanceLedger` persists `RemainingBudgetUsd`, `SpentTurns`, `MaxDepth`, `MaxFanOut`, `ActiveChildrenByParent`, and `HopCountBySession` locally in memory or atomically across hosts in `<P>_META` (`gov.run.<rootRunId>` CAS). Autonomous modes (`AutoApprove`, `AskOnRiskTrigger`) require explicit proposal-first opt-in, `ResetHopCountForStageOrHuman` checks caller authorization, and `AllowedPeerSlugs` defaults to deny-all when unconfigured.

---

## 2. Two-Level Orchestration (`AgentSdk.Statechart`)

Pure XState-inspired deterministic statechart engine — **zero I/O, zero NATS, zero timers inside the reducer**:

```csharp
namespace AgentSdk.Statechart;

public interface IStatechartEngine
{
    MachineState CreateInitialState(
        MachineDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null);

    MachineTransitionResult Step(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input);

    ChoiceEvaluationResult EvaluateChoice(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input);

    IReadOnlyList<string> GetLegalEvents(
        MachineDefinition definition,
        MachineState currentState);
}

public sealed record MachineTransitionResult(
    MachineState NextState,
    IReadOnlyList<MachineEffect> Effects,
    bool WasRejected = false,
    string? RejectionReason = null);
```

> **Current implementation:** `StatechartEngine`, `MachineBuilder`, `MachineJsonSerializer`, `SoftwareFactoryMachines`, `MermaidStatechartExporter`, and `StatechartPathChecker` are implemented in `src/AgentSdk.Statechart/`.

### Why Build Our Own Compact Pure Engine (Not Wrapping Alpha JS Engines)
Informed by Harel statechart semantics, SCXML, and public multi-agent failure studies (*MAST*: 41–86.7% multi-agent failures; *IAL-Scan*: unbounded loops; *ImpossibleBench*: test tampering):
- A pure ~800-line statechart engine delivers sub-millisecond transitions, full crash-safe replay, zero external Node runtime overhead (~200 MB saved), and **accurate static path checking** over token, retry, and deadline guards.
- Authoring supports **both** a fluent C# builder (taking advantage of C# 14/15 discriminated/union modeling) and a versioned JSON `MachineDefinition` IR (exportable to Mermaid/XState-subset JSON for visualization).

### Software Factory Macro + Micro Spine

```mermaid
stateDiagram-v2
    [*] --> Intake
    Intake --> Plan: triage.ready
    Plan --> PlanGate: plan.submitted
    PlanGate --> Plan: gate.revise [guard: retries_left & budget_ok]
    PlanGate --> DispatchTasks: gate.approved

    state DispatchTasks {
        [*] --> TaskDAG
        TaskDAG --> TaskImplement: spawn dotnet-expert child runs
        TaskImplement --> TaskVerifyGate: work.ok
        TaskVerifyGate --> TaskImplement: verify.fail [guard: retries_left & budget_ok]
        TaskVerifyGate --> ReviewFanOut: verify.pass
    }

    state ReviewFanOut {
        [*] --> CodeReview
        [*] --> SecurityAudit
        --
        CodeReview: Agent = pr-reviewer (provider != builder)
        SecurityAudit: Agent = security-auditor (read-only)
    }

    ReviewFanOut --> TaskImplement: review.changes_requested [guard: retries_left]
    ReviewFanOut --> ShipGate: review.approved
    ShipGate --> Ship: gate.approved
    Ship --> Done: pr.opened_or_merged
    ShipGate --> Escalated: gate.escalated
    Done --> [*]
```

### Core Statechart Features
1. **Hierarchical (compound) states & Parallel regions:** Concurrent `CodeReview` + `SecurityAudit` join cleanly before advancing.
2. **History states (`STOP` / `PARK` from any active state):** Any run can pause on human command or quota exhaustion and resume in the exact substate it left.
3. **Guarded model decisions (`choose_transition`):** Agents inside a state can choose among legal outgoing transitions via MCP; failed guards reject in-turn with exact error feedback.
4. **Child Machine DAGs:** A `Workstream` machine spawns dependent and parallel `Task` child machines over `IWorkQueue`.
5. **Externalized `RunBrief` & `RunState`:** Stored in KV/Object Store outside every LLM transcript so compacting or replacing an orchestrator session never loses requirements, IDs, or progress.
6. **Static Breadth-First Path Checker (CI Gate):** Explores all reachable state/guard combinations in milliseconds to prove invariants before deployment:
   - `Done` / `Ship` is unreachable without passing `VerifyGate` and required approval gates.
   - Every non-terminal state has a valid exit (no dead-end traps).
   - Every retry loop is strictly bounded by a counter or budget guard.
7. **Hardening & Leaderless Multi-Host Execution *(M10.5 `#63`, M11.4 `#69`)*:**
   - `MachineState` records `DefinitionId`, `DefinitionVersion`, and `StateHash` (failing closed on replay drift), clears `PassedGates` on subsequent build transitions, supports `By`/`byOwner` guards plus global `ABORT`/`ESCALATE`, guarded `RESUME`, and `CLOCK` inputs, and expands `StatechartPathChecker` to cover `Variables`, history maps, and park/resume edges.
   - In distributed fleets, any peer worker folds `<P>_RUN_IN` via OCC (`ExpectedLastSubjectSequence` + optional `run.snap.<runId>` checkpoint in `<P>_META`), emitting effects with deterministic `IdempotencyKey = fx-{runId}-{seq}-{i}` executed by the built-in `AgentWorkItemExecutor` (`fx.spawn_agent`, `fx.evaluate_gate`, `fx.park_for_human`/`escalate`/`complete_run`, `subagent.spawn`/`fork`, `session.wake_inbox`/`resolve_interaction`).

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
- Once `RetryCount >= MaxGateRetries` or `RemainingBudget <= 0`, the statechart circuit breaker transitions deterministically to **`EscalatedToHuman`** instead of looping silently.

---

## 4. Work Queues (`AgentSdk.WorkQueue`)

Designed to execute the exact same `WorkItem` contract over `InMemoryWorkQueue` (implemented in `src/AgentSdk.WorkQueue/`) or JetStream `WorkQueue` (`AgentSdk.Nats`, implemented in **M7/M11**).

### 4.1 Two-Tier Routing: Affinity vs. Capability Pool

| Routing Tier | Subject / Queue Pattern | Used For | Failover Behavior |
|---|---|---|---|
| **Host-Affinity Queue** | `fx.host.<workerId>.<lane>` | `Resume`, `Verify`-after-`Implement`, same-host `Fork` (where local git clone + warm vendor cache live) | If target worker's KV heartbeat expires, dispatcher restores checkpoint from `IArtifactStore` (for Antigravity `agy 1.6.3`, the single SQLite file `conversations/<sessionId>.db` verified in `P-04`) and re-routes to matching pool queue. |
| **Capability-Pool Queue** | `fx.pool.<profile>.<os>.<harness>.<lane>` | New tasks, fresh subagents, cross-model reviews | Any healthy worker matching `PlacementTags`, **`RequiredToolchains`**, **`RequiredHostCapabilities`** (e.g., `bw-daemon-socket`), free concurrency slots, and un-throttled `AccountId` pulls the item. |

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
