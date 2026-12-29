# Changelog

All notable changes to **AgentSDK.NET** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html). Every tagged `v*` release must have a curated, OSS-pure section here before tagging; [`.github/workflows/publish.yml`](.github/workflows/publish.yml) extracts the matching section via [`scripts/extract-release-notes.py`](scripts/extract-release-notes.py) and fails closed if it is missing or incomplete.

## [Unreleased]

_No unreleased changes yet._

## [0.1.0-preview.4] - 2026-12-29

Optional known-node targeting and zero-failover `StrictHost` routing. Behavior Trees still run pure in-process on a laptop or across a NATS JetStream fleet with zero host coupling by default—but when a step belongs on a specific machine, it can now opt into host capability requirements, soft worker affinity, or strict zero-failover pinning. JetStream KV tracks step ownership automatically so resumes, forks, and cancels route back to the owning worker.

```csharp
Bt.Sequence(
    // Default: tree doesn't know or care which machine runs it
    Bt.Agent("planner", id: "plan"),

    // Capability-routed: declare what the host must have
    Bt.Agent("builder", id: "build", placement: new()
    {
        RequiredHostCapabilities = ["gpu", "docker"],
    }),

    // Strict pin: known node on a disjoint NATS subject (zero failover)
    Bt.Gate("sign-ios", id: "sign", placement: new()
    {
        TargetWorkerId = new WorkerId("mac-studio-01"),
        StrictTarget = true,
    })
);
```

### Added

- **`AgentSdk.BehaviorTree` & source generator:** Optional `NodePlacementSpec` (`TargetWorkerId`, `StrictTarget`, `PlacementTags`, `RequiredHostCapabilities`) on `AgentNode` and `GateNode` (`Bt.Agent` / `Bt.Gate`), propagated onto `SpawnAgentEffect` and `EvaluateGateEffect` in both runtime (`CompiledBehaviorProgram` / `BehaviorTreeEngine`) and `[GeneratedBehaviorTree]`, with static validation rule `AGBT012`, renderer/differ support, and `BehaviorTreeJsonContext` registration.
- **`AgentSdk.WorkQueue`:** `RoutingMode.StrictHost = 3` (strict pin to `PreferredWorkerId` with zero failover even after heartbeat expiry) and optional `SessionId` / `OwnerWorkerId` metadata on `CancelAgentWorkPayload`.
- **`AgentSdk.Nats`:** Disjoint per-worker strict-host subject and durable consumer (`<prefix>.fx.host.<worker>.<lane>_strict` / `fx_strict_<worker>_<lane>`) so pinned work never leaks to sibling workers or burns `MaxDeliver` retries while a worker is offline; 4-layer effect-to-`WorkItem` routing enrichment (`effect.Placement` → `AgentPackage` capability defaults → `<prefix>_META` step ownership lookup for `resume`/`fork` and `CancelAgentEffect` → optional `NatsRunCoordinatorOptions.WorkItemEnricher`); and `<prefix>_META` step-ownership CRUD (`NatsRunStepOwnershipRecord`, `RecordStepOwnershipAsync` / `TryGetStepOwnershipAsync` / `ClearStepOwnershipAsync`) on `NatsRunStorage`, `NatsRunCoordinator`, and `NatsBehaviorTreeRunCoordinator`.
- **Wire compatibility:** Verified lossless round-trip of `RoutingMode.StrictHost` and node-targeting metadata through `effect.proto` / `EffectProtoMapper` with zero breaking wire changes.

### Fixed

- Hardened `SessionRuntimeBackgroundTaskTests` (deterministic `WarmAsync()` actor-mailbox barrier) and `BehaviorTreeValidatorTests` (JIT/coverage warmup before linear-scaling timing check) to eliminate CI timing flakes under parallel load.

### Verification

- `1,724` passing tests (`1,746` total, `0` failed, `22` skipped) across `net10.0` & `net11.0`, NativeAOT smoke (`PublishAot=true`, `0` IL warnings), `18 .nupkg + 18 .snupkg` verified, and 5/5 green CI (`ubuntu-24.04`, `windows-latest`, `macos-15-intel`, Hygiene, NativeAOT).

## [0.1.0-preview.3] - 2026-12-28

Cross-harness background task tracking, autonomous follow-up turns, and process-hosting, startup, and cost-accounting hardening across Claude Code, Antigravity, and Grok Build.

### Added

- **Ring 0 (`AgentSdk.Abstractions`):** Added `TurnOrigin` (`User`, `Autonomous`), `BackgroundTaskStatus`, `BackgroundTaskInfo`, `BackgroundTasksChangedEvent` (replace-snapshot semantics), `TurnEvent.Origin` / `TurnResult.Origin`, `SessionSnapshot.{ActiveBackgroundTasks, CompletedAutonomousTurns}`, `AgentCapabilities.SupportsBackgroundTasks` (`true` on Claude & Grok, `false` on Antigravity), and `AgentSessionOptions.{BackgroundTaskHoldTimeout, AutonomousTurnGraceWindow}`.
- **Session runtime (`AgentSdk.Session`):** Added background-task snapshot folding, user-turn-only `MaxTurns` accounting (both origins accrue `TotalSpentUsd`), parking/draining user `SendAsync` behind in-flight autonomous turns and grace window, deferred idle sleep and uptime recycling with monotonic hold + generation-token grace timers, autonomous turn budget caps, `OnVolatileEvent`, and lease release on launch-plan failure.
- **Concrete harnesses:** Added Claude `command_lifecycle`, repeated `system/init`, `background_tasks_changed`, autonomous follow-up turns, and prompt UUIDs; added ACP/Grok autonomous-turn lifecycle hooks (`_x.ai/*` background tasks, subagents, auto-wake turns, and `GROK_AUTO_WAKE=false` default when background tasks are disabled).
- **4-Way Wire Sync:** Updated `session.proto` (fields 22–24, 31–36) and span mappers, `NatsJsonContext`, `NatsLenientAgentEventSerializer`, `NatsSessionCreateRequest`, `NatsAgentClient` (`STARTUP_FAILED` → `AgentStartupException`), and `WorkerSessionRpcServer` live-delta forwarding and background slot tracking.

### Fixed

- **Process hosting & startup:** Preserved unrooted CLI lookup paths, failed fast on explicit missing paths, preferred real Unix executables over `$HOME`-referencing shell shims, hardened Windows `PATHEXT`/`TEMP` handling, harvested early process exit codes and redacted stderr into `AgentStartupException`, and un-shadowed `WorkerMcpServer` server-level handlers in `DirectAgentClient`.
- **Accounting & budgets:** Consumed Claude `model_usage_since_last_result` to prevent resume cost double-counting and recover zeroed usage on `error_max_budget_usd`; fixed `duration_api_ms` baselining on the first resumed result; threw `BudgetExceededException` when lifetime budget is exhausted.

## [0.1.0-preview.2] - 2026-12-28

Cross-harness contract parity, multimodal MCP and custom per-session MCP servers, ADR 0003 public API guardrails, and session runtime accounting/lifecycle fixes.

### Added

- **Governance & guardrails:** Added [ADR 0003](docs/adr/0003-public-api-design-and-agnostic-parity-guardrails.md) and 8 automated `PublicContractGuardrailTests` in `AgentSdk.Architecture.Tests` enforcing vendor-neutral Ring 0/1 APIs, `IAgentClient` symmetry, `AgentSessionOptions` ↔ `NatsSessionCreateRequest` parity, zero context-level `System.Text.Json` converters, and `HarnessConformanceSuite` coverage.
- **Cross-harness contracts & MCP:** Added `ContentDeltaKind` (`Text`, `Thinking`, `ToolInputJson`), `ParentToolUseId`, `TurnOutcome.Refusal`, `TurnEvent` / `TurnResult.Model`, nested `TurnDiagnostics` (+ Protobuf wire fields), `MaxStepsPerTurn`, `MaxCostPerTurnUsd`, `DisableBuiltInTools` / compiled `AllowedBuiltInTools`, provider-keyed `ProviderOptionsJson`, `AgentSessionOptions.Metadata`, `CanonicalToolKind.{ToolDiscovery, SkillInvoke, Subagent}`, `IAgentSession.WarmAsync`, multimodal `ImageContentBlock` MCP results, `McpToolAnnotations`, `McpServerConfig.AlwaysLoad`, `ISessionMcpServerProvider`, and `ClaudeSettingsSpec` / `ClaudeSettingsBuilder`.

### Fixed

- Preserved authoritative provider-reported per-turn costs (`TreatProcessCostAsCumulative = false`), fixed Claude per-turn `DurationApiMs` differencing and top-level model attribution, returned full `TurnResult` on `TurnOutcome.BudgetExceeded`, fixed caller cancellation and mid-turn `SleepAsync` detachment, and restored options and MCP providers on cold `AttachSessionAsync`.

## [0.1.0-preview.1] - 2026-12-27

Initial public preview of **AgentSDK.NET**—all 18 NativeAOT-compatible dual-TFM (`net10.0;net11.0`) packages spanning local laptop execution to zero-trust NATS JetStream multi-host agent fleets.

### Highlights

- **Three concrete harness drivers:** `AgentSdk.Harness.Claude`, `AgentSdk.Harness.Antigravity`, and `AgentSdk.Harness.Grok` (on shared `AgentSdk.Harness.Acp`) with `Warm` / `Sleep` (`0 MB RAM`) / `Resume` / `Fork` / `Cancel` lifecycle and isolated per-session bundles.
- **Three bundled Roslyn incremental source generators:** `[StronglyTypedId]`, `[GeneratedMcpToolPack]`, and `[GeneratedBehaviorTree]` with zero-allocation `Span<T>` / stack-first hot paths and reflection-free `System.Text.Json`.
- **Orchestration, gates & governance:** Pure Behavior Tree composite engine (`AgentSdk.BehaviorTree`, [ADR 0002](docs/adr/0002-behavior-tree-composites-and-source-generation.md)) with compositional workspace-mutation taint and gate-dominance verifier, deterministic `AgentSdk.StageGates` (build/test, diff ratchet, Draft 2020-12 schema, lockfile admission, cross-model review, human approval / `UndoWindow`), `AgentSdk.WorkQueue` + `AgentGovernor`, and multi-account quota pool.
- **Containment, fleet & interop:** Process hosting (`AgentSdk.Hosting.Processes`: OS sandboxing, crash-surviving holders, SHA-256 CLI pinning, credential-swap proxy, Unix socket hook shim), optional `AgentSdk.Nats` + `AgentSdk.Worker` (JetStream streams/KV/Object Store, Auth Callout, Edge Leaf nodes, ADR-51 schedules), optional `AgentSdk.Serialization.Protobuf` v3 wire interop, and `Microsoft.Extensions.AI` `IChatClient` adapter.

[Unreleased]: https://github.com/iamadamreed/AgentSDK.NET/compare/v0.1.0-preview.4...HEAD
[0.1.0-preview.4]: https://github.com/iamadamreed/AgentSDK.NET/compare/v0.1.0-preview.3...v0.1.0-preview.4
[0.1.0-preview.3]: https://github.com/iamadamreed/AgentSDK.NET/compare/v0.1.0-preview.2...v0.1.0-preview.3
[0.1.0-preview.2]: https://github.com/iamadamreed/AgentSDK.NET/compare/v0.1.0-preview.1...v0.1.0-preview.2
[0.1.0-preview.1]: https://github.com/iamadamreed/AgentSDK.NET/releases/tag/v0.1.0-preview.1
