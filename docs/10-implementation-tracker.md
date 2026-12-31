# 10 · Implementation Tracker

Live tracking mirror of milestones, epics, and issues in [`iamadamreed/AgentSDK.NET`](https://github.com/iamadamreed/AgentSDK.NET).

- **Visibility:** **PUBLIC** (`https://github.com/iamadamreed/AgentSDK.NET`)
- **Target Frameworks:** `net10.0;net11.0` (`IsAotCompatible=true`, `TreatWarningsAsErrors=true`, `EnablePackageValidation=true`)
- **Test Baseline:** **`1,724/1,724` passing** (`1,746` total, `0` failed, `22` skipped: `16` opt-in live probe/smoke tests unless `AGENTSDK_RUN_LIVE_AUTH_PROBES=1` / `AGENTSDK_RUN_LIVE_HARNESS_SMOKE=1` + `6` OS-specific tests on macOS) across 7 `TUnit` suites × 2 TFMs on `Microsoft.Testing.Platform` (**`84.6%` line / `78.6%` branch** merged hand-written coverage baseline at M9; `0` `*.g.cs` files via [`eng/coverage.settings.xml`](../eng/coverage.settings.xml))
- **CI Matrix:** 5 jobs in [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) (`Hygiene, Secrets & Formatting`, `ubuntu-24.04`, `macos-15-intel`, `windows-latest`, `native-aot-smoke`) with `nats-server 2.15.1` installed on all OS test jobs
- **Packaging Baseline:** **`18 .nupkg` + `18 .snupkg`** + **3 bundled Roslyn incremental source generators** (`AgentSdk.Identifiers.SourceGenerator`, `AgentSdk.Mcp.SourceGenerator`, `AgentSdk.BehaviorTree.SourceGenerator`) verified via [`scripts/verify-packages.sh`](../scripts/verify-packages.sh) (includes `README.md`, `net10.0`/`net11.0` DLLs, XML docs, and portable PDBs)
- **Benchmarks & NativeAOT Smoke:** [`benchmarks/AgentSdk.Benchmarks`](../benchmarks/AgentSdk.Benchmarks) (`BenchmarkDotNet 0.15.8`, `net10.0`, Arm64: `DynamicEngineFold21Events` `3.74 µs / 12.90 KB`, `GeneratedStructFold21Events` `0 B`, `ReplayEvents(100)` `0.87 µs / 3.62 KB`, `ReplayEvents(1000)` `9.53 µs / 34.39 KB`, `ProtobufDeserializeTurnEvent` `126.3 ns / 440 B`, `StjSerializeSnapshotBufferWriter` `450.5 ns / 312 B`) & [`samples/AgentSdk.AotSmoke`](../samples/AgentSdk.AotSmoke) (covers `[StronglyTypedId]`, `[GeneratedMcpToolPack]`, guarded `[GeneratedBehaviorTree]`, M5 resilience/security, M5.5 multi-account, M6 holder/sandbox, M7 NATS/wire JSON, M8 OSS/BCL, M9 Protobuf v3, M11 NATS MCP/micro, M12 Auth Callout/UndoWindow/topology, `preview.3` background tasks/autonomous turns, & `preview.4` `NodePlacementSpec`/`StrictHost`/step ownership checks)
- **Publishing:** GitHub Packages (`https://nuget.pkg.github.com/iamadamreed/index.json`) via [`.github/workflows/publish.yml`](../.github/workflows/publish.yml)
- **Next Active Milestone:** **None — All 14 Milestones (M0–M12) Closed**

---

## Milestone & Epic Overview

| Milestone | Epic | Done / Total | Status |
|---|---|---|---|
| [M0 · Live Protocol & Bundle Probes](https://github.com/iamadamreed/AgentSDK.NET/milestone/1) | [#25](https://github.com/iamadamreed/AgentSDK.NET/issues/25) | 4 / 4 | **Closed** |
| [M1 · Core Foundations, Capabilities, MCP & Session](https://github.com/iamadamreed/AgentSDK.NET/milestone/2) | [#26](https://github.com/iamadamreed/AgentSDK.NET/issues/26) | 6 / 6 | **Closed** |
| [M2 · Lean Harnesses & Cross-Provider Parity](https://github.com/iamadamreed/AgentSDK.NET/milestone/3) | [#27](https://github.com/iamadamreed/AgentSDK.NET/issues/27) | 3 / 3 | **Closed** |
| [M3 · Stage Gates, Statechart, WorkQueue & In-Memory Factory](https://github.com/iamadamreed/AgentSDK.NET/milestone/4) | [#28](https://github.com/iamadamreed/AgentSDK.NET/issues/28) | 4 / 4 | **Closed** |
| [M4 · Verification, Live Harness Parity & Benchmarks](https://github.com/iamadamreed/AgentSDK.NET/milestone/5) | [#46](https://github.com/iamadamreed/AgentSDK.NET/issues/46) | 5 / 5 | **Closed** |
| [M5 · Process Control, Resource Governance, Resilience & Safety](https://github.com/iamadamreed/AgentSDK.NET/milestone/10) | [#53](https://github.com/iamadamreed/AgentSDK.NET/issues/53) | 4 / 4 | **Closed** |
| [M5.5 · Multi-Account Credentials, Quota Pools & Failover](https://github.com/iamadamreed/AgentSDK.NET/milestone/11) | [#58](https://github.com/iamadamreed/AgentSDK.NET/issues/58) | 4 / 4 | **Closed** |
| [M6 · OS Kernel Sandboxing & Crash-Surviving Holders](https://github.com/iamadamreed/AgentSDK.NET/milestone/8) | [#48](https://github.com/iamadamreed/AgentSDK.NET/issues/48) | 3 / 3 | **Closed** |
| [M7 · NATS Distributed Fabric & Worker Fleet](https://github.com/iamadamreed/AgentSDK.NET/milestone/6) | [#29](https://github.com/iamadamreed/AgentSDK.NET/issues/29) | 4 / 4 | **Closed** |
| [M8 · Official OSS SDK Adoption](https://github.com/iamadamreed/AgentSDK.NET/milestone/7) | [#47](https://github.com/iamadamreed/AgentSDK.NET/issues/47) | 5 / 5 | **Closed** |
| [M9 · Polyglot Interop, Templates & Ecosystem](https://github.com/iamadamreed/AgentSDK.NET/milestone/9) | [#30](https://github.com/iamadamreed/AgentSDK.NET/issues/30) | 4 / 4 | **Closed** |
| [M10 · Correctness, Isolation, Sandbox & Gate Hardening](https://github.com/iamadamreed/AgentSDK.NET/milestone/12) | [#65](https://github.com/iamadamreed/AgentSDK.NET/issues/65) | 7 / 7 | **Closed** |
| [M11 · First-Class JetStream Multi-Host Agent Mesh](https://github.com/iamadamreed/AgentSDK.NET/milestone/13) | [#72](https://github.com/iamadamreed/AgentSDK.NET/issues/72) | 6 / 6 | **Closed** |
| [M12 · Operational Hardening, In-Loop Gates & Zero-Trust Fabric](https://github.com/iamadamreed/AgentSDK.NET/milestone/14) | [#79](https://github.com/iamadamreed/AgentSDK.NET/issues/79) | 6 / 6 | **Closed** |

---

## Package Maturity Matrix (All 18 Libraries)

| Ring | Package | Status | Notes |
|---|---|---|---|
| **Ring 0** | `AgentSdk.Abstractions` | **Implemented & Tested** | Zero deps; `[StronglyTypedId]` (`IStronglyTypedId<TSelf>`, `TryParseUtf8`, bundled generator, `AGID002`), SIMD `IdentifierGuard`, `readonly record struct` `TimestampedLine`/`ToolPermissionDecision`, `CanUseSerializeHandler` `AgentSdkJsonContext`, `gen_ai.*` tags |
| **Ring 0** | `AgentSdk.Hosting.Processes` | **Implemented & Tested** | `Utf8LinePipeReader`, `JsonRpcConnection`, `LocalProcessHost` (`0600` pre-launch files, `#if NET11_0_OR_GREATER`), `HolderProcessHost`, `SandboxedProcessHost`, `Sha256CliPinStore`, `CliModelCatalogValidator`, `OfflineToolchainEnvironment`, `EgressCredentialSwapProxy`, `UnixSocketToolHookShim`, `ContentDefinedWorkspaceChunker`, `SafeGitWorkspaceCloner` |
| **Ring 0** | `AgentSdk.Harness.Acp` | **Implemented & Tested** | Shared non-blocking ACP v1 driver & connection base |
| **Ring 0** | `AgentSdk.Harness.Antigravity` | **Implemented & Tested** | `agy acp` driver (concurrent OAuth via `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, canonical `HOME`, HTTP-only MCP, `_meta.antigravity.*`, `TryReadRefreshedAuthFile`) |
| **Ring 0** | `AgentSdk.Harness.Grok` | **Implemented & Tested** | `grok agent stdio` driver (`HOME`+`GROK_HOME` isolation, `_x.ai/session/fork`) |
| **Ring 0** | `AgentSdk.Harness.Claude` | **Implemented & Tested** | `stream-json` driver (`CLAUDE_CONFIG_DIR/skills`, `ClaudeHookConfigBuilder`, background-task & telemetry opt-outs) |
| **Ring 1** | `AgentSdk.Capabilities` | **Implemented & Tested** | `AgentPackage`, `SkillPackage`, `SkillStatusProbeRunner`, `TailContextInjector`, `CanonicalMcpServer`, `ToolPolicyCompiler`, `WorkerToolchainProbe`, `VYaml` frontmatter importer, `Semver` v3 matcher, `PathGlobMatcher`, `BundleMaterializer` |
| **Ring 1** | `AgentSdk.Mcp` | **Implemented & Tested** | Loopback `MCP 2026-07-28` on `ModelContextProtocol.AspNetCore 2.5.0`, bundled `[GeneratedMcpToolPack]` generator + `ICustomMcpTool` dict fast path, zero-transcoding `SseParser.Create<T>`, `McpJsonRpcHeaderScanner(ReadOnlySequence<byte>)`, `DeterministicSchemaWriter` UTF-8 fast path |
| **Ring 1** | `AgentSdk.Session` | **Implemented & Tested** | `SessionFold`, `CompiledToolPermissionPolicy`, `InMemorySessionStore`, `InMemoryArtifactStore`, `SessionRuntime` (refreshed auth commit before lease release, `_eventCounter` sync), `DirectAgentClient` (bundle re-materialization on attach) |
| **Ring 1** | `AgentSdk.StageGates` | **Implemented & Tested** | `Command`, `DiffRatchet`, `HumanApproval`, `ArtifactSchema` (`Corvus.Text.Json.Validator` Draft 2020-12), `CrossModelReview`, `LockfileAdmissionStageGate`, expanded `RiskTriggerPolicy`, `UndoWindowRecord`, `HierarchicalTriageClassifier`, `CompositeStageGate` |
| **Ring 1** | `AgentSdk.BehaviorTree` | **Implemented & Tested** | Pure Behavior Tree composite engine, `readonly record struct` `BehaviorStepResult<TState>`/`ActiveLeafCursor`, CoW `ref struct StepContext`, `CanUseSerializeHandler` `BehaviorTreeJsonContext`, `IRunReducer<TState, TInput>`, `BehaviorTreeValidator`, bundled `AgentSdk.BehaviorTree.SourceGenerator` (`0 B` generated fold; replaces `AgentSdk.Statechart`, see [ADR 0002](adr/0002-behavior-tree-composites-and-source-generation.md)) |
| **Ring 1** | `AgentSdk.WorkQueue` | **Implemented & Tested** | `AgentGovernor` (`AllowAutonomousApproval=false`, fail-closed peer ACL, zero-alloc `GovernanceAuthToken.TryVerify`), `WorkItemPayloadSerializer` (`ReadOnlySpan<byte>`), `RunTreeCoordinator`, `InMemoryWorkQueue` |
| **Ring 2** | `AgentSdk.Extensions.AI` | **Implemented & Tested** | Optional `IChatClient` adapter (`AsIChatClient`) |
| **Ring 2** | `AgentSdk.Extensions.DependencyInjection` | **Implemented & Tested** | `AddAgentSdk()` & `AddHarnessDriver()` helpers |
| **Ring 2** | `AgentSdk.Testing` | **Implemented & Tested** | `FakeAgentClient`, `InMemoryHarnessDriver`, `InMemoryHarnessConnection`, `FaultInjectingProcessHost`, `SessionTestFixtures` |
| **Ring 2** | `AgentSdk.Nats` | **Implemented & Tested** | JetStream/KV/ObjectStore fabric (`<P>_EVENTS`, `<P>_INBOX`, `<P>_GATES`, `<P>_SCHEDULES`, `<P>_CAP_VERSIONS`, `<P>_LEASES`), `AgentNatsSerializer<T>` direct buffer-writer codec, `CanUseSerializeHandler` `NatsJsonContext`, cached SIMD `SubjectRegistry`, zero-alloc `NatsTracePropagator`, `NatsRunCoordinator<TState, TInput>`, Auth Callout, Edge Leaf, zero-port MCP tunnel, `NatsAgentClient`, `AddAgentNats` |
| **Ring 2** | `AgentSdk.Worker` | **Implemented & Tested** | `AgentWorkerService` daemon (`ToolchainsToProbe` incl. `claude`, `grok`, `agy`), `OnDemandBundleArchiveCache`, `WorkerSessionRpcServer`, typed `AgentWorkItemExecutor(TypedWorkItemHandlers, ...)`, admission/breaker-gated pull loop, `AddAgentWorker`, `AgentSdk.Worker.Host` |
| **Ring 2** | `AgentSdk.Serialization.Protobuf` | **Implemented & Tested** | Optional Protobuf v3 wire interop (`ProtobufAgentSerializer`, single-pass span encoding/decoding for hot events, `agentsdk.session.v1` & `agentsdk.effect.v1`, packed `.proto` schemas, zero reflection) |

---

## Post-M12 Cross-Harness Parity, Runtime Hardening & Governance Guardrails (`v0.1.0-preview.2`)

- **Governance & Automated Anti-Drift Guardrails:** Added [ADR 0003](adr/0003-public-api-design-and-agnostic-parity-guardrails.md), updated `CLAUDE.md` (§2c), `CONTRIBUTING.md`, PR/issue templates, and `verify-oss-hygiene.sh` (21 markdown docs link-checked), and added 8 permanent `PublicContractGuardrailTests` in `AgentSdk.Architecture.Tests` enforcing vendor-neutral Ring 0/1 APIs, `IAgentClient` symmetry, cross-harness `AgentCapabilities` discipline, `AgentSessionOptions` ↔ `NatsSessionCreateRequest` parity, `RS00*` suppression limits, zero context-level STJ converters, and `HarnessConformanceSuite` coverage.
- **Cross-Harness Contracts:** Added `ContentDeltaKind` (`Text`, `Thinking`, `ToolInputJson`) and `ParentToolUseId` filtering, `TurnOutcome.Refusal`, `TurnEvent`/`TurnResult.Model`, nested `TurnDiagnostics` (Protobuf `TurnDiagnosticsProto`, `TurnPayloadProto` field 20/21, `TurnResultProto` field 22/23), `MaxStepsPerTurn`, `MaxCostPerTurnUsd`, `DisableBuiltInTools` / compiled `AllowedBuiltInTools` subset, provider-keyed `ProviderOptionsJson`, `AgentSessionOptions.Metadata`, `CanonicalToolKind.ToolDiscovery`/`SkillInvoke`/`Subagent`, `IAgentSession.WarmAsync`, multimodal `McpContentBlock` (`ImageContentBlock`), `McpToolAnnotations`, `McpServerConfig.AlwaysLoad` (Claude `alwaysLoad` + Antigravity `_meta.antigravity.eagerMcpServers`), `ISessionMcpServerProvider` (`/mcp-custom/{token}/{serverName}`), and `ClaudeSettingsSpec`/`ClaudeSettingsBuilder`.
- **Runtime & Accounting Fixes:** Preserved authoritative provider-reported per-turn cost (no default catalog overwrite, no double-delta; `TreatProcessCostAsCumulative = false`), fixed Claude `DurationApiMs` per-turn differencing and top-level model attribution, returned full `TurnResult` on `TurnOutcome.BudgetExceeded`, fixed caller `CancellationToken` and mid-turn `SleepAsync` clean active-turn detachment, and fixed `DirectAgentClient._sessions` eviction + cold `AttachSessionAsync` option and MCP provider restoration.

---

## Post-M12 Background Tasks, Autonomous Turns & Startup/Cost Hardening (`v0.1.0-preview.3`)

- **Ring 0 & Runtime:** Added `TurnOrigin`, `BackgroundTaskStatus`, `BackgroundTaskInfo`, `BackgroundTasksChangedEvent` (replace semantics), `SessionSnapshot.{ActiveBackgroundTasks, CompletedAutonomousTurns}`, `AgentCapabilities.SupportsBackgroundTasks`, `AgentSessionOptions.{BackgroundTaskHoldTimeout, AutonomousTurnGraceWindow}`, user-turn-only `MaxTurns` accounting (both origins accrue `TotalSpentUsd`), parking/draining user sends behind autonomous turns & grace windows, deferred sleep/uptime recycle timers, and `OnVolatileEvent`.
- **Harnesses & Wire Sync:** Added Claude `command_lifecycle` / `background_tasks_changed` / autonomous turns / prompt UUIDs, Grok `_x.ai/*` background tasks & `GROK_AUTO_WAKE=false` default, `session.proto` fields 22–24 & 31–36, `NatsAgentClient` `STARTUP_FAILED` → `AgentStartupException`, and `WorkerSessionRpcServer` live-delta forwarding & background slot tracking.
- **Process Hosting & Cost Fixes:** Preferred real Unix executables over `$HOME` shell shims, hardened Windows `PATHEXT`/`TEMP`, harvested early exit code & redacted stderr into `AgentStartupException`, un-shadowed `WorkerMcpServer` server-level handlers, consumed Claude `model_usage_since_last_result`, baselined `duration_api_ms` on first resumed result, and threw `BudgetExceededException` when lifetime budget is exhausted.

---

## Post-M12 Optional Known-Node Targeting & `StrictHost` Routing (`v0.1.0-preview.4`)

- **BehaviorTree & Source Generator:** Added optional `NodePlacementSpec` (`TargetWorkerId`, `StrictTarget`, `PlacementTags`, `RequiredHostCapabilities`) on `AgentNode`/`GateNode`, propagated onto `SpawnAgentEffect`/`EvaluateGateEffect` in runtime and `[GeneratedBehaviorTree]`, with `AGBT012` validation, renderer/differ support, and `BehaviorTreeJsonContext` registration.
- **WorkQueue & NATS:** Added `RoutingMode.StrictHost = 3` (disjoint `<p>.fx.host.<wid>.<lane>_strict` subject + `fx_strict_<wid>_<lane>` durable consumer, zero failover), optional `SessionId`/`OwnerWorkerId` on `CancelAgentWorkPayload`, `<P>_META` step-ownership CRUD (`NatsRunStepOwnershipRecord` at `run.step.<runId>.<nodeId>`), and the 4-layer effect-to-`WorkItem` enrichment pipeline (`NatsRunCoordinatorOptions.WorkItemEnricher`).
- **CI Test Reliability:** Hardened `SessionRuntimeBackgroundTaskTests` with deterministic `WarmAsync()` mailbox barriers and `BehaviorTreeValidatorTests` with JIT/coverage warmup before linear-scaling timing check.

---

## Verified Test Suite Breakdown (`1,724` Passing, `22` Skipped)

| Test Project | `net10.0` | `net11.0` | Scope |
|---|---|---|---|
| `AgentSdk.Architecture.Tests` | `17/17` | `17/17` | `ArchUnitNET` + `.csproj` XML dependency-matrix/cycle guards + `PublicContractGuardrailTests` (8 permanent anti-drift contract guardrails) |
| `AgentSdk.Extensions.Tests` | `75/75` | `75/75` | `AgentClientChatClient` (`IChatClient`), `AddAgentSdk` / `AddSessionMcpServerProvider` DI (incl. multi-account store/pool wiring), `[StronglyTypedId]`/`AGID002`/`TryParseUtf8`/`ReadOnlySetStringJsonConverter`, `ProcessHostCommandProbeRunner`, `AgentSdk.Testing` kit, Protobuf v3 wire compatibility & leniency (`TurnDiagnostics`, `Model`, `StrictHost`), reference template validation, observability asset validation |
| `AgentSdk.Harness.Tests` | `322/322` (`3` skipped) | `322/322` (`3` skipped) | Identifiers, `FakeTimeProvider`, golden fixtures, framing, RPC, `LocalProcessHost`/`HolderProcessHost`/`SandboxedProcessHost`, multi-account & concurrent Antigravity OAuth, `Sha256CliPinStore`/offline presets, `EgressCredentialSwapProxy`, `UnixSocketToolHookShim`, `ClaudeSettingsBuilder`/`ClaudeHookConfigBuilder`, `SafeGitWorkspaceCloner`, `HarnessConformanceSuite<TDriver>`, background tasks & autonomous turns, `model_usage_since_last_result`, `DisableBuiltInTools`, `AllowedBuiltInTools`, `ProviderOptionsJson` |
| `AgentSdk.Session.Tests` | `191/191` | `191/191` | `VYaml`/`Semver` v3/`PathGlobMatcher`, bundle materialization & cold-attach MCP/options restore, loopback `ModelContextProtocol.AspNetCore` + multimodal `ImageContentBlock` + `[GeneratedMcpToolPack]`/zero-DOM scanner/zero-transcoding SSE, `SecretRedactor`, `SessionFold`, `CompiledToolPermissionPolicy`, 4-tier watchdogs, background task hold & autonomous grace windows, `InMemoryAccountPool` failover, `GovernanceAuthToken` & fail-closed peer ACL, `Warm`/`Sleep`/`Resume`/`Fork`/Yield-and-Hibernate, `MaxCostPerTurnUsd` & clean caller cancellation |
| `AgentSdk.BehaviorTree.Tests` | `96/96` | `96/96` | Stage gates (`Corvus` Draft 2020-12, `JsonSchemaExporter`, `UnifiedDiffScanner`, `LockfileAdmissionStageGate`, `RiskTriggerPolicy`, `UndoWindowRecord`), null-safe review verdicts, Behavior Tree engine, `NodePlacementSpec`/`AGBT012`, parallel short-circuit/`fx.cancel_agent`, taint & gate-dominance verifier, `[GeneratedBehaviorTree]` guard lowering & placement codegen, governor, `RoutingMode.StrictHost`, work queue chaos, anti-deadlock, full E2E in-memory factory |
| `AgentSdk.Nats.Tests` | `134/134` | `134/134` | Ephemeral `nats-server 2.15.1 -js` & `Testcontainers.Nats` integration: `<P>_EVENTS`/`<P>_INBOX`/`<P>_GATES`/`<P>_LEASES`/`<P>_SCHEDULES`/`<P>_CAP_VERSIONS`, CAS `NatsSessionJournal`, `AgentNatsSerializer<T>`/`NatsJsonContext`/`SubjectRegistry`/`NatsTracePropagator`/`WorkItemPayloadSerializer`, `NatsSessionCreateRequest` parity, KV registries, streaming `NatsArtifactStore`, per-lane + strict-host work queue, `AckProgress`/DLQ, leaderless Behavior Tree fold, `<P>_META` step ownership & 4-layer enrichment, zero-port MCP tunnel, `NATS.Client.Services` micro discovery, ADR-51 schedules, immutable capability versions, Auth Callout, Edge Leaf mirroring, chunking & triage classifier |
| `AgentSdk.LiveProbes.Tests` | `27/27` (`8` skipped) | `27/27` (`8` skipped) | Host toolchain probe, temp git zero-pollution plan check, scratch-isolated CLI handshakes, cheapest-model guardrail unit tests, opt-in live auth probes (`AGENTSDK_RUN_LIVE_AUTH_PROBES=1`) & live harness smoke (`AGENTSDK_RUN_LIVE_HARNESS_SMOKE=1`) |

### M4 Verification Highlights

- **Live Cheapest-Model Smoke (`AGENTSDK_RUN_LIVE_HARNESS_SMOKE=1`, `net11.0`):** `antigravity` (`gemini-helium`, `ReasoningEffort.Low`) and `grok` (`grok-4.5`, `ReasoningEffort.Low`) passed end-to-end (`PONG`, file read, sleep/fork lifecycle, clean `git status`); `claude` (`haiku`, `ReasoningEffort.Low`) skipped cleanly when host OAuth token is expired.
- **Stryker.NET 5.2.0 Mutation Scores (`net10.0`, before → after):**
  - `AgentSdk.Hosting.Processes` (`Utf8LinePipeReader`, `JsonRpcConnection`): `68.53%` → **`79.90%`** (`+11.37 pp`)
  - `AgentSdk.Session` (`SessionFold`, `CompiledToolPermissionPolicy`): `53.21%` → **`80.05%`** (`+26.84 pp`)
  - `AgentSdk.Capabilities` (`ToolPolicyCompiler`): `46.19%` → **`77.16%`** (`+30.96 pp`)
  - `AgentSdk.BehaviorTree` (formerly `AgentSdk.Statechart` at M4): `53.77%` → **`66.75%`** (`+12.99 pp`; nightly Stryker updated to `tests/AgentSdk.BehaviorTree.Tests`)
  - `AgentSdk.StageGates` (`DiffRatchetStageGate`): `45.51%` → **`56.74%`** (`+11.24 pp`)
- **Production Bugs Caught by Mutation Testing:** Non-number JSON-RPC error `code` guard in `JsonRpcConnection.cs`; null `verdict.Findings` guard in `CrossModelReviewStageGate.cs`.

---

## Full Issue Breakdown

### M0 · Live Protocol & Bundle Probes (Epic [#25](https://github.com/iamadamreed/AgentSDK.NET/issues/25))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#1](https://github.com/iamadamreed/AgentSDK.NET/issues/1) | M0.1: Scratch-isolated unauthenticated handshakes & scrubbed golden fixtures (claude, agy, grok) | `probe`, `ring-0`, `testing` | **Done** |
| [#2](https://github.com/iamadamreed/AgentSDK.NET/issues/2) | M0.2: Live authenticated ACP turn, fork, permission & turnUsage wire probe (P-01 / P-02) | `probe`, `ring-0`, `harness:antigravity`, `priority:p1` | **Done** |
| [#3](https://github.com/iamadamreed/AgentSDK.NET/issues/3) | M0.3: Live authenticated Grok isolation & cross-host checkpoint restore probe (P-03 / P-04) | `probe`, `ring-0`, `harness:grok`, `harness:antigravity`, `priority:p1` | **Done** |
| [#4](https://github.com/iamadamreed/AgentSDK.NET/issues/4) | M0.4: End-to-end universal capability bundle parity probe across all 3 CLIs (P-05) | `probe`, `ring-1`, `capabilities`, `mcp`, `priority:p1` | **Done** |

### M1 · Core Foundations, Capabilities, MCP & Session (Epic [#26](https://github.com/iamadamreed/AgentSDK.NET/issues/26))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#5](https://github.com/iamadamreed/AgentSDK.NET/issues/5) | M1.1: Multi-target solution scaffold (net10.0;net11.0), CPM, analyzers, ArchitectureTests & vendored MIT skills | `feature`, `ring-0`, `testing` | **Done** |
| [#6](https://github.com/iamadamreed/AgentSDK.NET/issues/6) | M1.2: Implement AgentSdk.Abstractions & AgentSdk.Hosting.Processes | `feature`, `ring-0` | **Done** |
| [#7](https://github.com/iamadamreed/AgentSDK.NET/issues/7) | M1.3: Implement AgentSdk.Capabilities (Universal Agents, Skills, MCP & Tooling) | `feature`, `ring-1`, `capabilities` | **Done** |
| [#8](https://github.com/iamadamreed/AgentSDK.NET/issues/8) | M1.4: Implement AgentSdk.Mcp (Loopback Stateless HTTP MCP Server & McpGateway) | `feature`, `ring-1`, `mcp` | **Done** |
| [#9](https://github.com/iamadamreed/AgentSDK.NET/issues/9) | M1.5: Implement AgentSdk.Session (SessionFold, PermissionPolicy, SessionRuntime & DirectAgentClient) | `feature`, `ring-1` | **Done** |
| [#10](https://github.com/iamadamreed/AgentSDK.NET/issues/10) | M1.6: OSS CI/CD workflows (GitHub Actions CI, GitHub Packages publish, nightly mutation & hygiene gates) | `ci-cd`, `security` | **Done** |

### M2 · Lean Harnesses & Cross-Provider Parity (Epic [#27](https://github.com/iamadamreed/AgentSDK.NET/issues/27))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#11](https://github.com/iamadamreed/AgentSDK.NET/issues/11) | M2.1: Implement AgentSdk.Harness.Acp, Antigravity & Grok drivers | `feature`, `ring-0`, `harness:antigravity`, `harness:grok` | **Done** |
| [#12](https://github.com/iamadamreed/AgentSDK.NET/issues/12) | M2.2: Implement AgentSdk.Harness.Claude stream-json driver | `feature`, `ring-0`, `harness:claude` | **Done** |
| [#13](https://github.com/iamadamreed/AgentSDK.NET/issues/13) | M2.3: Shared HarnessConformanceSuite<TDriver> & live zero-pollution probe tests | `testing`, `ring-0`, `harness:claude`, `harness:antigravity`, `harness:grok` | **Done** |

### M3 · Stage Gates, Statechart, WorkQueue & In-Memory Factory (Epic [#28](https://github.com/iamadamreed/AgentSDK.NET/issues/28))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#14](https://github.com/iamadamreed/AgentSDK.NET/issues/14) | M3.1: Implement AgentSdk.StageGates (Command, DiffRatchet, ArtifactSchema, CrossModelReview & HumanApproval) | `feature`, `ring-1`, `security` | **Done** |
| [#15](https://github.com/iamadamreed/AgentSDK.NET/issues/15) | M3.2: Implement orchestration engine (originally `AgentSdk.Statechart`, superseded by `AgentSdk.BehaviorTree` + source generator — see [ADR 0002](adr/0002-behavior-tree-composites-and-source-generation.md)) | `feature`, `ring-1`, `behavior-tree` | **Done** |
| [#16](https://github.com/iamadamreed/AgentSDK.NET/issues/16) | M3.3: Implement AgentSdk.WorkQueue (AgentGovernor, RunTreeCoordinator & InMemoryWorkQueue) | `feature`, `ring-1`, `security` | **Done** |
| [#17](https://github.com/iamadamreed/AgentSDK.NET/issues/17) | M3.4: Implement AgentSdk.Extensions.AI, Extensions.DependencyInjection, Sample.Cli & E2E Factory Tests | `feature`, `ring-1`, `ring-2`, `testing` | **Done** |

### M4 · Verification, Live Harness Parity & Benchmarks (Epic [#46](https://github.com/iamadamreed/AgentSDK.NET/issues/46))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#39](https://github.com/iamadamreed/AgentSDK.NET/issues/39) | M4.1: Wire ACP session/set_config_option (model & thought_level) in Antigravity and --reasoning-effort in Grok | `feature`, `ring-0`, `harness:antigravity`, `harness:grok`, `priority:p0` | **Done** |
| [#40](https://github.com/iamadamreed/AgentSDK.NET/issues/40) | M4.2: Add guarded cheapest-model live C# harness compatibility smoke suite (Claude Haiku, Antigravity Helium, Grok 4.5 @ low) | `testing`, `ring-0`, `ring-1`, `harness:claude`, `harness:antigravity`, `harness:grok`, `priority:p0` | **Done** |
| [#33](https://github.com/iamadamreed/AgentSDK.NET/issues/33) | M4.3: Add BenchmarkDotNet microbenchmark suite (framing, fold, path checker) & close remaining skill-audit gaps | `testing`, `perf`, `ring-0`, `ring-1`, `priority:p1` | **Done** |
| [#41](https://github.com/iamadamreed/AgentSDK.NET/issues/41) | M4.4: Run Stryker.NET mutation testing on Ring 0–1 core and close surviving mutant gaps | `testing`, `ring-0`, `ring-1`, `priority:p1` | **Done** |
| [#42](https://github.com/iamadamreed/AgentSDK.NET/issues/42) | M4.5: Expand CI matrix with Windows validation and Linux NativeAOT PublishAot smoke gate | `testing`, `ci-cd`, `ring-0`, `ring-1`, `priority:p1` | **Done** |

### M5 · Process Control, Resource Governance, Resilience & Safety (Epic [#53](https://github.com/iamadamreed/AgentSDK.NET/issues/53))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#49](https://github.com/iamadamreed/AgentSDK.NET/issues/49) | M5.1: Implement cross-platform process-tree containment, OS resource quotas, signal escalation & exit classification | `feature`, `security`, `ring-0`, `area:processes`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#50](https://github.com/iamadamreed/AgentSDK.NET/issues/50) | M5.2: Implement bounded pipe/actor backpressure, 4-tier watchdogs, crash-loop circuit breakers & host admission control | `feature`, `security`, `ring-0`, `ring-1`, `area:processes`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#51](https://github.com/iamadamreed/AgentSDK.NET/issues/51) | M5.3: Harden workspace symlink/TOCTOU checks, untrusted Git execution, MCP SSRF/IMDS defenses & secret redaction | `feature`, `security`, `ring-0`, `ring-1`, `mcp`, `capabilities`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#52](https://github.com/iamadamreed/AgentSDK.NET/issues/52) | M5.4: Add process & resilience OpenTelemetry (process.*) instruments and cross-platform fault/security test suite | `testing`, `security`, `ring-0`, `ring-1`, `area:processes`, `priority:p0`, `status:ready-for-agent` | **Done** |

### M5.5 · Multi-Account Credentials, Quota Pools & Failover (Epic [#58](https://github.com/iamadamreed/AgentSDK.NET/issues/58))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#54](https://github.com/iamadamreed/AgentSDK.NET/issues/54) | M5.5.1: Add Ring 0 multi-account credential, refresh-coordinator & quota-pool contracts and fix LocalProcessHost FD fallback | `feature`, `security`, `ring-0`, `area:processes`, `priority:p0` | **Done** |
| [#55](https://github.com/iamadamreed/AgentSDK.NET/issues/55) | M5.5.2: Implement credential stores, single-flight OAuth refresh coordinator & harness driver auth wiring (Claude, Antigravity, Grok) | `feature`, `security`, `ring-0`, `harness:claude`, `harness:antigravity`, `harness:grok`, `priority:p0` | **Done** |
| [#56](https://github.com/iamadamreed/AgentSDK.NET/issues/56) | M5.5.3: Implement InMemoryAccountPool, CLI auth/quota probes & SessionRuntime sticky/pre-output failover wiring | `feature`, `security`, `ring-1`, `priority:p0` | **Done** |
| [#57](https://github.com/iamadamreed/AgentSDK.NET/issues/57) | M5.5.4: Add cross-platform multi-account/failover tests, OTel account metrics, NativeAOT smoke checks & architecture specs | `testing`, `security`, `docs`, `ring-0`, `ring-1`, `priority:p0` | **Done** |

### M6 · OS Kernel Sandboxing & Crash-Surviving Holders (Epic [#48](https://github.com/iamadamreed/AgentSDK.NET/issues/48))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#23](https://github.com/iamadamreed/AgentSDK.NET/issues/23) | M6.1: Implement HolderProcessHost detached crash-survival, dead-man leases & PID-reuse-safe reattachment | `feature`, `ring-0`, `security`, `area:processes`, `priority:p1` | **Done** |
| [#43](https://github.com/iamadamreed/AgentSDK.NET/issues/43) | M6.2: Implement SandboxedProcessHost for Linux (bwrap + seccomp + egress proxy/pasta) and macOS (Seatbelt) | `feature`, `ring-0`, `security`, `area:processes`, `priority:p1` | **Done** |
| [#44](https://github.com/iamadamreed/AgentSDK.NET/issues/44) | M6.3: Add adversarial sandbox escape, filesystem-bomb, secret-leak & holder crash-recovery test suite | `testing`, `ring-0`, `security`, `area:processes`, `priority:p1` | **Done** |

### M7 · NATS Distributed Fabric & Worker Fleet (Epic [#29](https://github.com/iamadamreed/AgentSDK.NET/issues/29))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#18](https://github.com/iamadamreed/AgentSDK.NET/issues/18) | M7.1: Implement AgentSdk.Nats fabric specs, SubjectRegistry, SessionJournal (CAS + lost-ack recovery) & KV registries | `feature`, `ring-2`, `nats`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#19](https://github.com/iamadamreed/AgentSDK.NET/issues/19) | M7.2: Implement NATS WorkQueue, 10s AckProgress loop, MAX_DELIVERIES advisory Term, W3C baggage & NatsAgentClient | `feature`, `ring-2`, `nats`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#20](https://github.com/iamadamreed/AgentSDK.NET/issues/20) | M7.3: Implement AgentSdk.Worker daemon, on-demand capability bundle cache, AddAgentNats/AddAgentWorker & Worker.Host | `feature`, `ring-2`, `nats`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#21](https://github.com/iamadamreed/AgentSDK.NET/issues/21) | M7.4: Add tests/AgentSdk.Nats.Tests integration suite (Testcontainers.Nats + ephemeral nats-server -js) | `testing`, `ring-2`, `nats`, `priority:p0`, `status:ready-for-agent` | **Done** |

### M8 · Official OSS SDK Adoption (Epic [#47](https://github.com/iamadamreed/AgentSDK.NET/issues/47))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#32](https://github.com/iamadamreed/AgentSDK.NET/issues/32) | M8.1: Refactor WorkerMcpServer onto official ModelContextProtocol.AspNetCore SDK (2.5.0) | `feature`, `ring-1`, `mcp`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#34](https://github.com/iamadamreed/AgentSDK.NET/issues/34) | M8.2: Replace hand-rolled McpGateway SSE parser with BCL System.Net.ServerSentEvents.SseParser & evaluate McpClient bridge | `feature`, `ring-1`, `mcp`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#35](https://github.com/iamadamreed/AgentSDK.NET/issues/35) | M8.3: Adopt Corvus.Text.Json.Validator (Draft 2020-12), BCL JsonSchemaExporter & unified diff deduplication in AgentSdk.StageGates | `feature`, `ring-1`, `security`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#36](https://github.com/iamadamreed/AgentSDK.NET/issues/36) | M8.4: Adopt ModelContextProtocol.Extensions.Skills / VYaml for YAML frontmatter & evaluate Semver v3 in AgentSdk.Capabilities | `feature`, `ring-1`, `capabilities`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#37](https://github.com/iamadamreed/AgentSDK.NET/issues/37) | M8.5: Unify duplicated path glob matching onto Microsoft.Extensions.FileSystemGlobbing | `feature`, `ring-1`, `security`, `priority:p2`, `status:ready-for-agent` | **Done** |

### M9 · Polyglot Interop, Templates & Ecosystem (Epic [#30](https://github.com/iamadamreed/AgentSDK.NET/issues/30))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#22](https://github.com/iamadamreed/AgentSDK.NET/issues/22) | M9.1: Implement AgentSdk.Serialization.Protobuf (agentsdk.session.v1 & agentsdk.effect.v1) with wire compatibility tests | `feature`, `ring-2`, `area:protobuf`, `priority:p1` | **Done** |
| [#24](https://github.com/iamadamreed/AgentSDK.NET/issues/24) | M9.2: Add reference workflow templates for GitHub Issue-to-PR software factory & Chat MCP bridges | `docs`, `ring-2`, `priority:p2` | **Done** |
| [#45](https://github.com/iamadamreed/AgentSDK.NET/issues/45) | M9.3: Add OpenTelemetry gen_ai.* & process.* collector config, Grafana dashboards & alert rules for worker fleets | `docs`, `ring-2`, `priority:p2` | **Done** |
| [#38](https://github.com/iamadamreed/AgentSDK.NET/issues/38) | M9.4: Evaluate Stately C# XState port (1.0) & track OSS protocol SDK readiness (ACP, Claude Agent, StreamJsonRpc) | `feature`, `ring-1`, `statechart`, `priority:p2` | **Done** |

### M10 · Correctness, Isolation, Sandbox & Gate Hardening (Epic [#65](https://github.com/iamadamreed/AgentSDK.NET/issues/65))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#59](https://github.com/iamadamreed/AgentSDK.NET/issues/59) | M10.1: Fix cumulative cost over-counting, human-wait watchdogs, actor deadlocks & two-epoch separation | `bug`, `ring-0`, `ring-1`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#60](https://github.com/iamadamreed/AgentSDK.NET/issues/60) | M10.2: Harden Claude, Grok/ACP & Antigravity harness isolation, forks, tool names & outcomes | `bug`, `probe`, `security`, `ring-0`, `harness:claude`, `harness:grok`, `harness:antigravity`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#61](https://github.com/iamadamreed/AgentSDK.NET/issues/61) | M10.3: Fix out-of-process HolderDaemon fallback, Linux bwrap/pasta/seccomp & macOS Seatbelt gaps | `bug`, `security`, `ring-0`, `area:processes`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#62](https://github.com/iamadamreed/AgentSDK.NET/issues/62) | M10.4: Harden SSRF IP blocklists, DNS checks, container-socket guards & secret redaction | `bug`, `security`, `ring-0`, `ring-1`, `mcp`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#63](https://github.com/iamadamreed/AgentSDK.NET/issues/63) | M10.5: Close silent-pass gaps in CommandStageGate, DiffRatchetStageGate & CrossModelReviewStageGate | `bug`, `security`, `ring-1`, `testing`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#64](https://github.com/iamadamreed/AgentSDK.NET/issues/64) | M10.6: Fix NATS revision-gated watches, consumer leaks, CAS session fences, APFS collisions & wire leniency | `bug`, `security`, `ring-2`, `area:nats`, `area:worker`, `area:protobuf`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#80](https://github.com/iamadamreed/AgentSDK.NET/issues/80) | M10.7: Enable concurrent Antigravity OAuth accounts via isolated file token storage | `feature`, `probe`, `testing`, `security`, `ring-0`, `harness:antigravity`, `priority:p1`, `status:ready-for-agent` | **Done** |

### M11 · First-Class JetStream Multi-Host Agent Mesh (Epic [#72](https://github.com/iamadamreed/AgentSDK.NET/issues/72))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#66](https://github.com/iamadamreed/AgentSDK.NET/issues/66) | M11.1: Upgrade CI to nats-server 2.15.1, consolidate `<P>_EVENTS` stream & preserve full session options | `feature`, `ring-2`, `area:nats`, `ci-cd`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#67](https://github.com/iamadamreed/AgentSDK.NET/issues/67) | M11.2: Implement `<P>_LEASES`, reactive quota sync, distributed OAuth mutex & dead-worker takeover | `feature`, `security`, `ring-2`, `area:nats`, `area:worker`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#68](https://github.com/iamadamreed/AgentSDK.NET/issues/68) | M11.3: Implement `ICollaborationBusHandler`, `<P>_INBOX`, `ISubagentBusHandler` & KV CAS fan-in barriers | `feature`, `ring-1`, `ring-2`, `mcp`, `area:nats`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#69](https://github.com/iamadamreed/AgentSDK.NET/issues/69) | M11.4: Implement leaderless `<P>_RUN_IN` `IRunReducer<TState, TInput>` fold (`NatsRunCoordinator<TState, TInput>`), `<P>_GATES`, `IGovernanceLedger` & `AgentWorkItemExecutor` incl. `fx.cancel_agent` | `feature`, `ring-1`, `ring-2`, `behavior-tree`, `area:nats`, `priority:p0`, `status:ready-for-agent` | **Done** |
| [#70](https://github.com/iamadamreed/AgentSDK.NET/issues/70) | M11.5: Stream `NatsArtifactStore`, add `IWorkspaceSynchronizer` & cross-host `SleepAsync()` session migration | `feature`, `ring-0`, `ring-2`, `area:nats`, `area:worker`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#71](https://github.com/iamadamreed/AgentSDK.NET/issues/71) | M11.6: Implement zero-port NATS-tunneled MCP gateway & `NATS.Client.Services` worker discovery/drain | `feature`, `security`, `ring-1`, `ring-2`, `mcp`, `area:nats`, `area:worker`, `priority:p1`, `status:ready-for-agent` | **Done** |

### M12 · Operational Hardening, In-Loop Gates & Zero-Trust Fabric (Epic [#79](https://github.com/iamadamreed/AgentSDK.NET/issues/79))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#73](https://github.com/iamadamreed/AgentSDK.NET/issues/73) | M12.1: Add SHA-256 CLI pin store, catalog validation & offline toolchain opt-out presets | `feature`, `security`, `ring-0`, `ring-1`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#74](https://github.com/iamadamreed/AgentSDK.NET/issues/74) | M12.2: Implement `LockfileAdmissionStageGate`, `RiskyPathGlobs` & `AllowMsgSchedules` exact-bytes `UndoWindow` | `feature`, `security`, `ring-1`, `ring-2`, `area:nats`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#75](https://github.com/iamadamreed/AgentSDK.NET/issues/75) | M12.3: Implement sub-20ms in-loop `PostToolUse` / `PostToolBatch` hook shim & egress credential-swap proxy | `feature`, `security`, `ring-0`, `ring-1`, `mcp`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#76](https://github.com/iamadamreed/AgentSDK.NET/issues/76) | M12.4: Add proposal-first autonomy opt-in, authenticated hop reset, cache-safe `SkillStatusProbe` & lessons injection | `feature`, `security`, `ring-1`, `capabilities`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#77](https://github.com/iamadamreed/AgentSDK.NET/issues/77) | M12.5: Upgrade OTel `gen_ai.*` semconv, per-call `llm_request` spans, `TRACEPARENT` propagation & supervised NATS reconnects | `feature`, `perf`, `ring-0`, `ring-1`, `ring-2`, `area:nats`, `priority:p1`, `status:ready-for-agent` | **Done** |
| [#78](https://github.com/iamadamreed/AgentSDK.NET/issues/78) | M12.6: Implement Auth Callout scoped JWT issuer, Edge Leaf Node mirroring & triage/chunking primitives | `feature`, `security`, `ring-2`, `area:nats`, `area:worker`, `priority:p2`, `status:ready-for-agent` | **Done** |
