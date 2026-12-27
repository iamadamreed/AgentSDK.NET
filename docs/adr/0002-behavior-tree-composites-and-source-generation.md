# ADR 0002: Behavior Tree Composites, Compositional Taint Verification, and Roslyn Source Generation

- **Status:** Accepted
- **Date:** 2026-12-27
- **Supersedes:** `AgentSdk.Statechart` (Harel/XState-style runtime statechart engine & BFS path checker)
- **Related:** [ADR 0001](0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md), [06 · Orchestration, Stage Gates, Subagents & Work Queues](../06-orchestration-gates-and-queues.md)

---

## 1. Context

`AgentSdk.Statechart` originally modeled software-factory workflows using a pure Harel statechart engine with compound states, parallel regions, shallow/deep history maps, and a breadth-first state-space path checker (`StatechartPathChecker`).

While pure and deterministic, real-world authoring and maintenance surfaced three structural problems — especially when **AI coding agents** author, review, and evolve orchestration flows:

1. **Non-local graph complexity:** Every new retry loop, park/resume edge, cancellation branch, or parallel fan-out adds cross-product transitions, manual history restoration, and boilerplate `on` handlers across sibling states.
2. **State-space explosion in BFS verification:** Verifying gate-ordering invariants across combinations of `Variables`, counters, history maps, and parallel regions scales exponentially with graph size.
3. **Allocation-heavy heap replay:** Each `StatechartEngine.Step` allocates immutable dictionaries, hash sets, and path arrays across compound/parallel transitions (`15.24 µs` / `53.90 KB` per 21-event Issue-to-PR fold under NativeAOT).

We evaluated three orchestration paradigms from first principles:

1. **Behavior Tree Composites** (`Select`, `Fallback`, `Sequence`, `Parallel`, `Agent`, `Gate`, `Await`, `Rule`, `Use`, `Directive`) + bundled Roslyn source generator (`[GeneratedBehaviorTree]`).
2. **Raw Harel Statecharts** (`StatechartEngine` — compound/parallel states, history maps, explicit transition tables).
3. **Durable Replay Coroutines** (deterministic `async`/`await` workflows replaying an event log from the start on every wakeup).

---

## 2. First-Principles Comparison

| Criterion | **Behavior Tree Composites + Source Gen (`AgentSdk.BehaviorTree`)** | Raw Harel Statecharts (`AgentSdk.Statechart`) | Durable Replay Coroutines |
|---|---|---|---|
| **AI-agent authorability & reviewability** | **High.** Structured tree of orthogonal composites (`Sequence`, `Fallback`, `Parallel`, `Select`). One-way top-to-bottom Unicode blueprint (`BehaviorTreeRenderer.Render`) makes intent obvious in diffs. | **Medium–Low.** Non-local transition edges, manual history wiring, and implicit event precedence cause subtle bugs when agents edit JSON/DSL definitions. | **Medium.** Familiar C# syntax, but implicit replay determinism hazards (`DateTime.Now`, non-deterministic branching, ordering-sensitive edits) break in-flight runs. |
| **Global interrupts (`PARK` / `RESUME` / `ABORT` / `ESCALATE`)** | **Built-in & local.** Leading `RuleNode` reflexes on the root `SelectNode` handle global controls uniformly without polluting every node. | **Verbose.** Requires root-level handlers plus careful shallow/deep history restoration maps. | **Fragile.** Requires manual try/catch, cancellation-token propagation, and durable checkpointing boilerplate. |
| **Parallel short-circuit & cancellation** | **First-class.** `ParallelNode` (`All`, `Any`, `Quorum`) automatically emits `CancelAgentEffect` (`fx.cancel_agent`) for remaining sibling leaves on failure or early win. | **Manual.** Requires explicit exit transitions and sibling-abort bookkeeping across parallel regions. | **Possible**, via `Task.WhenAll`/`WhenAny`, but harder to serialize mid-flight across host crashes and `SleepAsync()` hibernation. |
| **Static safety verification** | **Compositional & linear/polynomial.** `BehaviorTreeValidator.Validate` tracks workspace-mutation taint and gate dominance directly over the AST with deterministic `MaxTickStepBound`. | **Exponential.** BFS (`StatechartPathChecker`) suffers state-space explosion as counters, variables, and parallel regions grow. | **None.** Arbitrary imperative control flow cannot be statically checked for gate bypasses, dead ends, or unbounded retries without model extraction. |
| **Version drift & replay safety** | **Fail-closed SHA-256 `FlowHash`.** Every flow genome (dynamic or generated) exposes `FlowId`, `FlowVersion`, and canonical `FlowHash` via `IRunReducer<TState, TInput>`. | `DefinitionId`, `DefinitionVersion`, and `StateHash` (manual JSON canonicalization). | High risk of replay divergence after routine code refactors unless strict versioned replay branches are maintained forever. |
| **NativeAOT 21-event fold latency & allocation** | **`0.44 µs` / `0.00 KB` alloc** (`32-byte` `GeneratedState` struct via `[GeneratedBehaviorTree]`) | **`15.24 µs` / `53.90 KB` alloc** | **`0.92 µs` / `5.68 KB` alloc** |
| **Distributed leaderless execution** | **Direct fit.** Shared `IRunReducer<TState, TInput>` contract plugs directly into `NatsRunCoordinator<TState, TInput>` over `<P>_RUN_IN` OCC. | Separate statechart-specific coordinator (`NatsStatechartRunCoordinator`). | Requires dedicated replay host/timer infrastructure or re-executing user code on every wake. |

---

## 3. Decision

Replace `AgentSdk.Statechart` with **`AgentSdk.BehaviorTree`**, preserving the same strict Ring 1 boundary (zero NATS, zero I/O, zero reflection, `IsAotCompatible=true`, `net10.0;net11.0`) and keeping the **exact 18-package solution count** by bundling the Roslyn incremental source generator (`AgentSdk.BehaviorTree.SourceGenerator`) inside `AgentSdk.BehaviorTree`'s NuGet package under `analyzers/dotnet/cs/` (`PrivateAssets="all"`).

### Key Design Pillars

1. **Compact orthogonal AST & canonical JSON genome (`BehaviorTreeDefinition`):**
   - Composites: `SelectNode`, `FallbackNode`, `SequenceNode`, `ParallelNode` (`All`, `Any`, `Quorum`).
   - Leaves & control: `AgentNode` (`MutatesWorkspace`, `ProducesArtifacts`, `RequiresGates`), `GateNode` (`MarkGateOnPass`, `ClearGatesOnFail`), `AwaitNode`, `RuleNode`, `UseNode`, `DirectiveNode`.
   - Effects: `SpawnAgentEffect`, `CancelAgentEffect` (`fx.cancel_agent`), `EvaluateGateEffect`, `ParkForHumanEffect`, `EscalateEffect`, `CompleteRunEffect`.
   - Shared pure contract: `IRunReducer<TState, TInput>` implemented by both dynamic `IBehaviorFlow` (`BehaviorTreeEngine`) and compile-time `[GeneratedBehaviorTree]` types.

2. **Compositional workspace-mutation taint & gate-dominance verifier (`BehaviorTreeValidator.Validate`):**
   - Walks the tree bottom-up/compositionally rather than enumerating Cartesian states.
   - Computes per-subtree summaries: **entry/exit outcomes**, **workspace-mutation taint** (whether any reachable `AgentNode` has `MutatesWorkspace = true` without a subsequent dominating `GateNode` passing), **must-pass gate dominance** (guaranteeing protected actions such as `Ship` or `Complete` cannot execute with untrusted/tainted workspace state), **cycle/retry bounds** (`BehaviorCountSpec`), and a deterministic **`MaxTickStepBound`** for sandbox metering.
   - Fails fast with structured `BehaviorValidationReport(IsValid, MaxTickStepBound, Problems)`.

3. **Zero-allocation Roslyn source generation (`[GeneratedBehaviorTree]`):**
   - Accepts either inline JSON (`"""{...}"""`) or a relative `*.flow.json` path from `AdditionalFiles`.
   - Runs the same compositional validator at **compile time**, reporting diagnostics on invalid genomes before tests even execute.
   - Emits `FlowId`, `FlowVersion`, `FlowHash`, `Blueprint`, a compact `32-byte` value-type `GeneratedState` struct using bitmasks, `StartStruct()`, `StepStruct(...)`, `CueId`, and `IRunReducer<GeneratedState, BehaviorInput>` — 100% reflection-free and NativeAOT-safe.

4. **Uniform runtime & MCP integration:**
   - Worker HTTP MCP exposes `choose_branch` (replacing `choose_transition`) returning `{ accepted, nextSummary, guardError, legalCues }`.
   - `AgentSdk.Nats` exposes the generic leaderless `NatsRunCoordinator<TState, TInput>` over `<P>_RUN_IN` OCC, supporting both dynamic `BehaviorState` and source-generated struct flows plus `fx.cancel_agent`.
   - `SoftwareFactoryFlows` replaces `SoftwareFactoryMachines` with `CreateIssueToPrFlow(...)` and `CreateAdaptiveTieredIssueToPrFlow(...)`.

---

## 4. NativeAOT Benchmark Evidence

Measured on the canonical 21-event Issue-to-PR workflow fold under NativeAOT:

| Implementation | Time / Fold | Allocated / Fold | Runtime State Size | Relative Speedup vs. Raw Statechart |
|---|---:|---:|---:|---:|
| **`[GeneratedBehaviorTree]` struct flow** | **`0.44 µs`** | **`0.00 KB`** | **`32 bytes`** | **`34.6×` faster, zero heap alloc** |
| Durable replay coroutine | `0.92 µs` | `5.68 KB` | Replay log | `16.6×` faster |
| Raw `StatechartEngine` (baseline) | `15.24 µs` | `53.90 KB` | Heap record graph | `1.0×` |

The source-generated Behavior Tree reducer is **2.1× faster than a replay coroutine with zero heap allocations** and **34.6× faster than the legacy raw statechart engine**, while preserving full static safety guarantees and crash-safe leaderless event sourcing.

---

## 5. Consequences

### Positive
- Dramatically simpler, tree-structured workflow authoring and human-readable Unicode/Mermaid blueprints.
- Compile-time validation and zero-allocation `32-byte` struct execution under NativeAOT.
- Parallel sibling cancellation (`CancelAgentEffect` / `fx.cancel_agent`) becomes a guaranteed primitive instead of ad-hoc orchestration code.
- Compositional taint and gate-dominance analysis eliminates BFS state-space blowup.
- Exact 18-package NuGet footprint preserved via bundled analyzer packaging (`analyzers/dotnet/cs/AgentSdk.BehaviorTree.SourceGenerator.dll`, verified in `scripts/verify-packages.sh`).

### Trade-offs & Mitigations
- **Breaking rename:** Consumers referencing `AgentSdk.Statechart`, `SoftwareFactoryMachines`, `StatechartPathChecker`, `NatsStatechartRunCoordinator`, or MCP tool `choose_transition` must migrate to `AgentSdk.BehaviorTree`, `SoftwareFactoryFlows`, `BehaviorTreeValidator`, `NatsRunCoordinator<TState, TInput>`, and `choose_branch`.
- **Source-generator packaging complexity:** Bundling an analyzer `.dll` inside a multi-targeted (`net10.0;net11.0`) package requires `SkipGetTargetFrameworkProperties="true"` and explicit `PackagePath="analyzers/dotnet/cs"`, guarded automatically by `scripts/verify-packages.sh`.
