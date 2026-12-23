# 10 · Implementation Tracker

Live tracking mirror of milestones, epics, and issues in [`iamadamreed/AgentSDK.NET`](https://github.com/iamadamreed/AgentSDK.NET).

- **Visibility:** **PUBLIC** (`https://github.com/iamadamreed/AgentSDK.NET`)
- **Target Frameworks:** `net10.0;net11.0` (`IsAotCompatible=true`, `TreatWarningsAsErrors=true`, `EnablePackageValidation=true`)
- **Test Baseline:** **`416/416` passing** (`0` failed, `8` opt-in live auth probe tests skipped unless `AGENTSDK_RUN_LIVE_AUTH_PROBES=1`) across 6 `TUnit` suites × 2 TFMs on `Microsoft.Testing.Platform` (**`84.7%` line / `84.3%` branch** merged hand-written coverage; `0` `*.g.cs` files via [`eng/coverage.settings.xml`](../eng/coverage.settings.xml))
- **CI Status:** **Green** — Run [`51351907486`](https://github.com/iamadamreed/AgentSDK.NET/actions/runs/51351907486) (`3a14419`): `Hygiene, Secrets & Formatting`, `ubuntu-24.04`, and `macos-15` all **success**
- **Packaging Baseline:** **`18 .nupkg` + `18 .snupkg`** verified via [`scripts/verify-packages.sh`](../scripts/verify-packages.sh) (includes `README.md`, `net10.0`/`net11.0` DLLs, XML docs, and portable PDBs)
- **Publishing:** GitHub Packages (`https://nuget.pkg.github.com/iamadamreed/index.json`) via [`.github/workflows/publish.yml`](../.github/workflows/publish.yml)
- **Next Active Milestone:** **M4 · NATS Distributed Fabric & Worker Fleet**

---

## Milestone & Epic Overview

| Milestone | Epic | Done / Total | Status |
|---|---|---|---|
| [M0 · Live Protocol & Bundle Probes](https://github.com/iamadamreed/AgentSDK.NET/milestone/1) | [#25](https://github.com/iamadamreed/AgentSDK.NET/issues/25) | 4 / 4 | **Closed** |
| [M1 · Core Foundations, Capabilities, MCP & Session](https://github.com/iamadamreed/AgentSDK.NET/milestone/2) | [#26](https://github.com/iamadamreed/AgentSDK.NET/issues/26) | 6 / 6 | **Closed** |
| [M2 · Lean Harnesses & Cross-Provider Parity](https://github.com/iamadamreed/AgentSDK.NET/milestone/3) | [#27](https://github.com/iamadamreed/AgentSDK.NET/issues/27) | 3 / 3 | **Closed** |
| [M3 · Stage Gates, Statechart, WorkQueue & In-Memory Factory](https://github.com/iamadamreed/AgentSDK.NET/milestone/4) | [#28](https://github.com/iamadamreed/AgentSDK.NET/issues/28) | 4 / 4 | **Closed** |
| [M4 · NATS Distributed Fabric & Worker Fleet](https://github.com/iamadamreed/AgentSDK.NET/milestone/5) | [#29](https://github.com/iamadamreed/AgentSDK.NET/issues/29) | 0 / 9 | **Open** |
| [M5 · Production Hardening, Sandboxing & Polyglot Interop](https://github.com/iamadamreed/AgentSDK.NET/milestone/6) | [#30](https://github.com/iamadamreed/AgentSDK.NET/issues/30) | 0 / 5 | **Open** |

---

## Package Maturity Matrix (All 18 Libraries)

| Ring | Package | Status | Notes |
|---|---|---|---|
| **Ring 0** | `AgentSdk.Abstractions` | **Implemented & Tested** | Zero deps; validated IDs, errors, polymorphic `AgentEvent`, `gen_ai.*` tags, `AgentSdkJsonContext` |
| **Ring 0** | `AgentSdk.Hosting.Processes` | **Implemented & Tested** | `Utf8LinePipeReader`, `JsonRpcConnection`, `LocalProcessHost` (BOM-free UTF-8, `#if NET11_0_OR_GREATER`), `FakeProcessHost`, `SafeGitWorkspaceCloner` |
| **Ring 0** | `AgentSdk.Harness.Acp` | **Implemented & Tested** | Shared non-blocking ACP v1 driver & connection base |
| **Ring 0** | `AgentSdk.Harness.Antigravity` | **Implemented & Tested** | `agy acp` driver (`HOME`-relative isolation, HTTP-only MCP, `_meta.antigravity.*`) |
| **Ring 0** | `AgentSdk.Harness.Grok` | **Implemented & Tested** | `grok agent stdio` driver (`HOME`+`GROK_HOME` isolation, `_x.ai/session/fork`) |
| **Ring 0** | `AgentSdk.Harness.Claude` | **Implemented & Tested** | `stream-json` driver (`CLAUDE_CONFIG_DIR/skills`, background-task & telemetry opt-outs) |
| **Ring 1** | `AgentSdk.Capabilities` | **Implemented & Tested** | `AgentPackage`, `SkillPackage`, `CanonicalMcpServer`, `ToolPolicyCompiler`, `WorkerToolchainProbe`, importers, `BundleMaterializer` |
| **Ring 1** | `AgentSdk.Mcp` | **Implemented & Tested** | Loopback `MCP 2026-07-28` Stateless Streamable HTTP (`RequestDelegate`), 6 tool packs, `McpGateway` (SSE→HTTP + auth injection) |
| **Ring 1** | `AgentSdk.Session` | **Implemented & Tested** | `SessionFold`, `CompiledToolPermissionPolicy`, `InMemorySessionStore`, `InMemoryArtifactStore`, `SessionRuntime`, `DirectAgentClient` |
| **Ring 1** | `AgentSdk.StageGates` | **Implemented & Tested** | `Command`, `DiffRatchet`, `ArtifactSchema`, `CrossModelReview`, `HumanApproval`, `CompositeStageGate` |
| **Ring 1** | `AgentSdk.Statechart` | **Implemented & Tested** | Pure Harel/XState engine, DSL, JSON IR (`ReadOnlySetStringJsonConverter`), Mermaid export, `StatechartPathChecker` (557 states verified) |
| **Ring 1** | `AgentSdk.WorkQueue` | **Implemented & Tested** | `AgentGovernor`, `RunTreeCoordinator`, `InMemoryWorkQueue` (`p0/p1/p2` + `<5m` fork priority, `AckWait`/`AckProgress`, quota backoff, DLQ) |
| **Ring 2** | `AgentSdk.Extensions.AI` | **Implemented & Tested** | Optional `IChatClient` adapter (`AsIChatClient`) |
| **Ring 2** | `AgentSdk.Extensions.DependencyInjection` | **Implemented & Tested** | `AddAgentSdk()` & `AddHarnessDriver()` helpers |
| **Ring 2** | `AgentSdk.Testing` | **Implemented & Tested** | `FakeAgentClient`, `InMemoryHarnessDriver`, `InMemoryHarnessConnection`, `FaultInjectingProcessHost`, `SessionTestFixtures` |
| **Ring 2** | `AgentSdk.Nats` | **Scaffolded (M4)** | Next active milestone — JetStream/KV/ObjectStore fabric & `NatsAgentClient` |
| **Ring 2** | `AgentSdk.Worker` | **Scaffolded (M4)** | Next active milestone — distributed worker daemon & on-demand bundle cache |
| **Ring 2** | `AgentSdk.Serialization.Protobuf` | **Scaffolded (M5)** | Optional Protobuf v3 wire interop (`agentsdk.session.v1` / `agentsdk.effect.v1`) |

---

## Verified Test Suite Breakdown (`416` Passing, `8` Opt-In Skipped)

| Test Project | `net10.0` | `net11.0` | Scope |
|---|---|---|---|
| `AgentSdk.Architecture.Tests` | `9/9` | `9/9` | `ArchUnitNET` + `.csproj` XML dependency-matrix & cycle guards |
| `AgentSdk.Extensions.Tests` | `21/21` | `21/21` | `AgentClientChatClient` (`IChatClient`), `AddAgentSdk` DI, `ProcessHostCommandProbeRunner`, `AgentSdk.Testing` kit |
| `AgentSdk.Harness.Tests` | `100/100` | `100/100` | Identifiers, `FakeTimeProvider`, 7 golden fixtures, framing, RPC, `LocalProcessHost`, `SafeGitWorkspaceCloner`, `HarnessConformanceSuite<TDriver>`, tool classification & ACP mapping |
| `AgentSdk.Session.Tests` | `39/39` | `39/39` | `bitwarden` import, zero-pollution materialization, loopback MCP + Gateway, `SessionFold`, permissions, `Warm`/`Sleep`/`Resume`/`Fork`/Yield-and-Hibernate, store/policy hotspots, seeded `SessionRuntime` MBT |
| `AgentSdk.Statechart.Tests` | `32/32` | `32/32` | Stage gates, statechart engine, shallow/deep history, BFS path checker, governor, work queue chaos, anti-deadlock, full E2E in-memory factory |
| `AgentSdk.LiveProbes.Tests` | `7/7` (`4` skipped) | `7/7` (`4` skipped) | Host toolchain probe, temp git zero-pollution plan check, scratch-isolated CLI handshakes, opt-in live auth probes (`AGENTSDK_RUN_LIVE_AUTH_PROBES=1`) |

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
| [#15](https://github.com/iamadamreed/AgentSDK.NET/issues/15) | M3.2: Implement AgentSdk.Statechart (Engine, Fluent DSL, JSON IR, Mermaid & Static BFS Path Checker) | `feature`, `ring-1`, `statechart` | **Done** |
| [#16](https://github.com/iamadamreed/AgentSDK.NET/issues/16) | M3.3: Implement AgentSdk.WorkQueue (AgentGovernor, RunTreeCoordinator & InMemoryWorkQueue) | `feature`, `ring-1`, `security` | **Done** |
| [#17](https://github.com/iamadamreed/AgentSDK.NET/issues/17) | M3.4: Implement AgentSdk.Extensions.AI, Extensions.DependencyInjection, Sample.Cli & E2E Factory Tests | `feature`, `ring-1`, `ring-2`, `testing` | **Done** |

### M4 · NATS Distributed Fabric & Worker Fleet (Epic [#29](https://github.com/iamadamreed/AgentSDK.NET/issues/29))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#18](https://github.com/iamadamreed/AgentSDK.NET/issues/18) | M4.1: Implement AgentSdk.Nats fabric specs, SubjectRegistry, SessionJournal (CAS + lost-ack recovery) & KV registries | `feature`, `ring-2`, `nats`, `priority:p0` | **Open** |
| [#19](https://github.com/iamadamreed/AgentSDK.NET/issues/19) | M4.2: Implement NATS WorkQueue, 10s AckProgress loop, MAX_DELIVERIES advisory Term, W3C baggage & NatsAgentClient | `feature`, `ring-2`, `nats`, `priority:p0` | **Open** |
| [#20](https://github.com/iamadamreed/AgentSDK.NET/issues/20) | M4.3: Implement AgentSdk.Worker daemon, on-demand capability bundle cache, AddAgentNats/AddAgentWorker & Worker.Host | `feature`, `ring-2`, `nats`, `priority:p0` | **Open** |
| [#21](https://github.com/iamadamreed/AgentSDK.NET/issues/21) | M4.4: Add tests/AgentSdk.Nats.Tests integration suite (Testcontainers.Nats + ephemeral nats-server -js) | `testing`, `ring-2`, `nats`, `priority:p0` | **Open** |
| [#32](https://github.com/iamadamreed/AgentSDK.NET/issues/32) | M4.5: Refactor WorkerMcpServer onto official ModelContextProtocol.AspNetCore SDK (2.5.0) | `feature`, `ring-1`, `mcp`, `priority:p1`, `status:ready-for-agent` | **Open** |
| [#34](https://github.com/iamadamreed/AgentSDK.NET/issues/34) | M4.6: Replace hand-rolled McpGateway SSE parser with BCL System.Net.ServerSentEvents.SseParser & evaluate McpClient bridge | `feature`, `ring-1`, `mcp`, `priority:p1`, `status:ready-for-agent` | **Open** |
| [#35](https://github.com/iamadamreed/AgentSDK.NET/issues/35) | M4.7: Adopt Corvus.Text.Json.Validator (Draft 2020-12), BCL JsonSchemaExporter & unified diff deduplication in AgentSdk.StageGates | `feature`, `ring-1`, `security`, `priority:p1`, `status:ready-for-agent` | **Open** |
| [#36](https://github.com/iamadamreed/AgentSDK.NET/issues/36) | M4.8: Adopt ModelContextProtocol.Extensions.Skills / VYaml for YAML frontmatter & evaluate Semver v3 in AgentSdk.Capabilities | `feature`, `ring-1`, `capabilities`, `priority:p1`, `status:ready-for-agent` | **Open** |
| [#37](https://github.com/iamadamreed/AgentSDK.NET/issues/37) | M4.9: Unify duplicated path glob matching onto Microsoft.Extensions.FileSystemGlobbing | `feature`, `ring-1`, `security`, `priority:p2`, `status:ready-for-agent` | **Open** |

### M5 · Production Hardening, Sandboxing & Polyglot Interop (Epic [#30](https://github.com/iamadamreed/AgentSDK.NET/issues/30))

| Issue | Title | Labels | Status |
|---|---|---|---|
| [#22](https://github.com/iamadamreed/AgentSDK.NET/issues/22) | M5.1: Implement AgentSdk.Serialization.Protobuf (agentsdk.session.v1 & agentsdk.effect.v1) | `feature`, `ring-2`, `priority:p1` | **Open** |
| [#23](https://github.com/iamadamreed/AgentSDK.NET/issues/23) | M5.2: Implement HolderProcessHost crash-survival & SandboxedProcessHost (bwrap/pasta/Seatbelt) | `feature`, `ring-0`, `security`, `priority:p1` | **Open** |
| [#24](https://github.com/iamadamreed/AgentSDK.NET/issues/24) | M5.3: Reference templates for GitHub Issue-to-PR automation, Chat MCP bridges & OpenTelemetry dashboards | `docs`, `ring-2`, `priority:p2` | **Open** |
| [#33](https://github.com/iamadamreed/AgentSDK.NET/issues/33) | M5.4: Add BenchmarkDotNet suite (framing, fold, path checker) & close remaining skill-audit gaps | `testing`, `perf`, `ring-0`, `ring-1`, `priority:p2`, `status:ready-for-agent` | **Open** |
| [#38](https://github.com/iamadamreed/AgentSDK.NET/issues/38) | M5.5: Evaluate Stately C# XState port (1.0) & track OSS protocol SDK readiness (ACP, Claude Agent, StreamJsonRpc) | `feature`, `ring-1`, `statechart`, `priority:p2` | **Open** |
