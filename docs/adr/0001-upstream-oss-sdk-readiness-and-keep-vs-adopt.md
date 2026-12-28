# ADR 0001: Upstream OSS SDK Readiness Audit and Keep-vs-Adopt Decisions

- **Status:** Accepted
- **Date:** 2026-12-24
- **Milestone / Issue:** M9.4a ([Issue #38](https://github.com/iamadamreed/AgentSDK.NET/issues/38))
- **Related Docs:**
  - [02 · Architecture & Layer Boundaries](../02-architecture-and-layers.md)
  - [04 · Universal Agents, Skills, MCP & Tooling Parity](../04-universal-agents-skills-mcp-and-tooling.md)
  - [06 · Orchestration, Stage Gates, Subagents & Work Queues](../06-orchestration-gates-and-queues.md)
  - [10 · Implementation Tracker](../10-implementation-tracker.md)

---

## 1. Context & Adoption Criteria

During M8 ([Epic #47](https://github.com/iamadamreed/AgentSDK.NET/issues/47)), AgentSDK.NET replaced hand-rolled infrastructure with official .NET BCL APIs and mature OSS packages wherever those libraries satisfied the project's architectural and security invariants. As the final pre-ecosystem audit (M9.4a), this ADR records the adopted M1–M8 baseline, explains why specific upstream candidates were rejected or deferred, and establishes a watchlist for re-evaluation.

Every candidate dependency evaluated for inclusion in `src/` must satisfy all five gates:

1. **Permissive OSS license:** Only MIT, Apache-2.0, BSD-2-Clause, or BSD-3-Clause licenses are permitted so consumers can embed and redistribute AgentSDK.NET without commercial encumbrance. Packages with commercial or dual-licensing restrictions are excluded (explicitly excluding **`JsonSchema.Net`** due to its commercial EULA).
2. **Multi-target compatibility (`net10.0;net11.0`):** Libraries must build and pass tests cleanly across both supported target frameworks defined in [`Directory.Build.props`](../../Directory.Build.props) without conditional source forks or unsupported target-framework fallbacks.
3. **NativeAOT and trimming safety (`IsAotCompatible=true`):** Libraries must produce **zero `IL2xxx` / `IL3xxx` warnings** under `PublishAot=true` (verified continuously by the `native-aot-smoke` CI job) and must not rely on unannotated runtime reflection or dynamic code generation (`System.Reflection.Emit`).
4. **Zero `NuGetAudit` advisories:** All direct and transitive dependencies are centrally pinned in [`Directory.Packages.props`](../../Directory.Packages.props) with `CentralPackageTransitivePinningEnabled=true`, `NuGetAudit=true`, `NuGetAuditMode=all`, and `NuGetAuditLevel=low`.
5. **Strict Ring 0 / Ring 1 dependency boundaries:** Layering rules in [02 · Architecture & Layer Boundaries](../02-architecture-and-layers.md) are enforced by `AgentSdk.Architecture.Tests` (`ArchUnitNET` + `.csproj` XML checks). `AgentSdk.Abstractions` remains BCL-only, Ring 0 packages never pull in Ring 1/2 frameworks or NATS, and Ring 1 libraries avoid coupling to concrete vendor harnesses or transport stacks.

---

## 2. Adopted Upstream & BCL Libraries (M1–M8 Baseline)

The table below captures the official OSS and BCL libraries adopted through M8 and pinned in [`Directory.Packages.props`](../../Directory.Packages.props):

| Library / API | Pinned Version | Ring / Consuming Project | Role | Rationale |
|---|---|---|---|---|
| `ModelContextProtocol.AspNetCore` | `2.5.0` | Ring 1 · `AgentSdk.Mcp` | Loopback stateless Streamable HTTP MCP server (`MCP 2026-07-28`) | Official MCP C# SDK; eliminates custom protocol framing for worker tool packs. *(Test suites also pin `ModelContextProtocol 2.5.0` for `McpClient` E2E verification.)* |
| `System.Net.ServerSentEvents.SseParser` | BCL (`net10.0;net11.0`) | Ring 1 · `AgentSdk.Mcp` | Streaming SSE parser inside `McpGateway` and `WorkerMcpServer` | Replaces the hand-rolled SSE parser with a zero-dependency, allocation-light BCL primitive wrapped in byte-bounded stream enforcement. |
| `Corvus.Text.Json.Validator` | `5.8.15` | Ring 1 · `AgentSdk.StageGates` | Draft 2020-12 JSON Schema validation in `ArtifactSchemaStageGate` | Permissive OSS alternative to `JsonSchema.Net` (excluded for its commercial EULA). Uses `JsonSchemaEvaluator.Compile` with `JsonSchemaCodeGeneration.Disabled`, avoiding `$id`-less schema collisions and staying NativeAOT-safe. |
| `System.Text.Json.Schema.JsonSchemaExporter` | BCL (`net10.0;net11.0`) | Ring 1 · `AgentSdk.StageGates` | Exports `ReviewVerdictSchemaJson` in `CrossModelReviewStageGate` | Generates schema directly from `StageGatesJsonContext.Default.ReviewVerdict` source-generated metadata with zero extra dependencies. |
| `VYaml` | `1.6.2` | Ring 1 · `AgentSdk.Capabilities` | YAML frontmatter parser in `ClaudeMarkdownImporter` | `YamlParser.FromBytes` provides zero-reflection, NativeAOT-safe UTF-8 parsing that preserves quoted commas and nested blocks in `SKILL.md` / agent frontmatter. |
| `Semver` | `3.0.0` | Ring 1 · `AgentSdk.Capabilities` | npm-style SemVer range matching in `SemVerRangeMatcher` | Delegates range parsing to `SemVersionRange.TryParseNpm` for accurate toolchain and skill constraint evaluation. |
| `Microsoft.Extensions.FileSystemGlobbing` | `11.0.1` | Ring 1 · `AgentSdk.Capabilities` (reused by `AgentSdk.Session`, `AgentSdk.StageGates`) | Unified path globbing via `PathGlobMatcher` | Standardizes glob semantics across capability policies, permissions, and diff/human stage gates (with a bounded non-backtracking fallback for `?` globs). |
| `NATS.Net` | `3.4.1` | Ring 2 · `AgentSdk.Nats` | JetStream, KV, ObjectStore, and Core NATS distributed fabric | Official .NET NATS client with NativeAOT support; isolated in optional Ring 2 so Rings 0–1 remain 100% NATS-free. |
| `Google.Protobuf` + `Grpc.Tools` | `3.37.1` / `2.86.0` | Ring 2 · `AgentSdk.Serialization.Protobuf` | Optional Protobuf v3 wire interop (`agentsdk.*.v1`) | Official Google runtime and build-time codegen (`Grpc.Tools` marked `PrivateAssets="all"`). Scoped to optional Ring 2 interop package (M9.1 / [#22](https://github.com/iamadamreed/AgentSDK.NET/issues/22)). |

> **Note on `Microsoft.Extensions.*.Abstractions`:** Ring 0–2 projects reference `Microsoft.Extensions.{AI,Caching,DependencyInjection,Hosting,Logging}.Abstractions` (`11.0.1` / `11.1.0`) conditionally (`Condition="'$(TargetFramework)' != 'net11.0'"`) where they are already bundled in the `net11.0` shared framework.

### Explicitly Removed Candidate: `ModelContextProtocol.Extensions.Skills` (`2.5.0`)

During M8.4 ([#36](https://github.com/iamadamreed/AgentSDK.NET/issues/36)), `ModelContextProtocol.Extensions.Skills 2.5.0` was evaluated and **removed** from `Directory.Packages.props` and `AgentSdk.Capabilities` for two reasons:

1. Its `SkillFrontmatter` and `SkillValidation` helpers are `internal` and therefore inaccessible for AgentSDK.NET's universal importer and validation pipeline.
2. Taking the dependency would pull `ModelContextProtocol.Core` into Ring 1 `AgentSdk.Capabilities`, violating the lean separation between capability definitions/importers and MCP transport hosting (`AgentSdk.Mcp`).

Parsing YAML frontmatter directly with `VYaml 1.6.2` plus shared `YamlScalarFormatter` achieves full parity without Ring 1 dependency bloat.

---

## 3. Intentionally Retained First-Party Components & Watchlist

All candidate versions below were verified against NuGet as of **December 2026**.

### 3.1 `AgentSdk.Statechart` — Pure Harel Statechart Engine & Static Path Checker

> **Superseded Note:** `AgentSdk.Statechart` was subsequently superseded by **`AgentSdk.BehaviorTree`** (composite behavior trees, compositional taint verification, and Roslyn source generation) — see [ADR 0002](0002-behavior-tree-composites-and-source-generation.md). The historical evaluation below is preserved for traceability.

- **Evaluated Candidates:**
  - **Stately C# `XState` (`0.1.0-beta.1`):** Pre-1.0 beta release; lacks an equivalent to the static BFS `@xstate/graph` checker and does not target `net11.0`.
  - **`Stateless`:** Mature general-purpose FSM library, but models mutable runtime state machines without Harel orthogonal (parallel) regions or deep history states needed for `STOP`/`PARK`/`RESUME` and concurrent review fan-out.
  - **`Microsoft.Agents.AI.Workflows`:** Models an executor DAG for agent workflows rather than deterministic Harel statecharts with pure reducers, event-sourced replay, and guard-evaluated choice transitions.
- **Decision:** **Keep** `AgentSdk.Statechart` (`StatechartEngine`, `MachineBuilder`, `MachineJsonSerializer`, `MermaidStatechartExporter`, `StatechartPathChecker`).
- **Rationale:** Zero I/O, zero NATS, full replay determinism, compound/parallel/deep-history semantics, and compile-time/CI invariant proofs via `StatechartPathChecker` (as documented in [06 · Orchestration, Stage Gates, Subagents & Work Queues](../06-orchestration-gates-and-queues.md)).
- **Re-evaluation Trigger:** Re-evaluate Stately C# `XState` upon a stable **`1.0`** release targeting `net10.0;net11.0` with NativeAOT compatibility. Even if adopted for runtime reduction, **retain `StatechartPathChecker`** unless an equivalent static BFS guard/reachability verifier ships upstream.

### 3.2 `Utf8LinePipeReader` + `JsonRpcConnection` (`AgentSdk.Hosting.Processes`)

- **Evaluated Candidate:** **`StreamJsonRpc` (`2.26.154`)**
- **Decision:** **Keep** `Utf8LinePipeReader` and `JsonRpcConnection`.
- **Rationale:** AgentSDK.NET's crash-surviving holder architecture (`HolderFrameJournal` with CRC32 torn-write recovery) requires **push-based, numbered-line framing** so frames can be journaled on arrival and deterministically replayed after worker crash/reattach. `StreamJsonRpc` assumes stream-owned `HeaderDelimitedMessageHandler` / `NewLineDelimitedMessageHandler` semantics and introduces substantial Ring 0 dependency bloat (Visual Studio threading/utility graph) without supporting journaled line-sequence replay.
- **Re-evaluation Trigger:** Re-evaluate only if `StreamJsonRpc` adds NativeAOT-annotated, zero-bloat push-based line framing with external sequence/journal hooks suitable for Ring 0.

### 3.3 `AgentSdk.Harness.Acp` — Shared ACP v1 Driver

- **Evaluated Candidates:**
  - **`SvcSystems.AI.AgentClientProtocol` (`1.0.0-alpha.15`):** Community pre-1.0 alpha; API surface and maintenance stability are not ready for a Ring 0 foundation package.
  - **Official `agentclientprotocol` organization:** No official C# SDK is published on NuGet yet.
- **Decision:** **Keep** `AgentSdk.Harness.Acp` (used by `AgentSdk.Harness.Antigravity` and `AgentSdk.Harness.Grok`).
- **Rationale:** Our compact driver already handles verified vendor extensions (`_meta.antigravity.*`, `_x.ai/session/fork`), non-blocking permission callbacks, and strict `AgentSdk.Hosting.Processes` containment with zero extra dependencies.
- **Re-evaluation Trigger:** Re-evaluate when an **official or widely adopted stable `1.0` NativeAOT-compatible ACP C# SDK** ships with `net10.0;net11.0` support and extensible `_meta` / custom method hooks.

### 3.4 `AgentSdk.Harness.Claude` — Claude Code CLI `stream-json` Driver

- **Evaluated Candidate:** **`Anthropic` (`13.25.0`)**
- **Decision:** **Keep** `AgentSdk.Harness.Claude`.
- **Rationale:** `Anthropic` is a **Messages API HTTP SDK** only. It does not implement the `claude` CLI `stream-json` stdin/stdout control protocol (`can_use_tool`, session init/resume/fork events, isolated `CLAUDE_CONFIG_DIR/skills`), nor does it support subscription OAuth (`setup-token`) flows used by local/worker CLI harnesses. In addition, the package is not NativeAOT-annotated (`IsAotCompatible=true` / zero `IL2xxx`/`IL3xxx` warnings are unverified for trimming).
- **Re-evaluation Trigger:** Re-evaluate if Anthropic publishes an official, NativeAOT-safe **Claude Agent / CLI control-protocol** C# SDK covering `stream-json` and OAuth session isolation.

### 3.5 `AgentSdk.Hosting.Processes` — Process Containment, Sandboxing & Detached Holders

- **Evaluated Candidate:** **`CliWrap` (`3.12.0`)**
- **Decision:** **Keep** `AgentSdk.Hosting.Processes` (`LocalProcessHost`, `HolderProcessHost`, `HolderDaemon`, `SandboxedProcessHost`).
- **Rationale:** `CliWrap` excels at high-level command invocation and piping, but AgentSDK.NET requires OS-level containment, crash survival, and kernel sandboxing primitives outside `CliWrap`'s scope:
  - **`.NET 11` `ProcessStartInfo.InheritedHandles = []`** explicit handle allowlisting (preventing descriptor/secret leaks to child CLIs) and `KillOnParentExit`.
  - **Win32 Job Objects** (`Win32JobObject`) for hard process-tree termination, active-process caps, memory limits, and CPU rate caps.
  - **Linux cgroups v2** (`LinuxContainment`) for dedicated scope OOM detection/kills, plus **`bwrap` + seccomp-BPF** sandboxing (`LinuxBwrapSandboxBuilder`, `LinuxSeccompBpfBuilder`).
  - **macOS Seatbelt** profile enforcement (`MacOsSeatbeltProfileBuilder`, `MacOsContainment`).
  - **Detached `HolderDaemon` + `HolderFrameJournal`** with dead-man parent leases, PID-reuse-safe identity inspection (`ProcessIdentityInspector`), and Unix-socket peer auth (`HolderIpcPeerAuth`).
  - **NativeAOT `[LibraryImport]` P/Invoke** bindings across `libc`, `libproc`, and `kernel32.dll` with zero reflection.
- **Re-evaluation Trigger:** Re-evaluate only for narrow leaf helper scenarios (never core `IProcessHost`, holder, or sandbox layers) if future .NET BCL APIs subsume parts of `LocalProcessHost` containment natively.

---

## 4. Summary Watchlist Matrix & Upgrade Cadence

| Component | Candidate | Verified Version | Decision | Re-evaluation Trigger |
|---|---|---|---|---|
| `AgentSdk.StageGates` (schema validation) | `JsonSchema.Net` | *(Excluded)* | **Reject** (adopted `Corvus.Text.Json.Validator 5.8.15`) | License change from commercial EULA to permissive MIT/Apache-2.0/BSD |
| `AgentSdk.Capabilities` (YAML frontmatter) | `ModelContextProtocol.Extensions.Skills` | `2.5.0` | **Remove** (adopted `VYaml 1.6.2`) | Public `SkillFrontmatter`/`SkillValidation` API decoupled from `ModelContextProtocol.Core` |
| `AgentSdk.Statechart` | Stately C# `XState` | `0.1.0-beta.1` | **Keep** first-party | Stable `1.0` with `net10.0;net11.0` & NativeAOT support *(keep `StatechartPathChecker`)* |
| `AgentSdk.Statechart` | `Stateless` | *(N/A — paradigm mismatch)* | **Keep** first-party | N/A (mutable FSM; lacks orthogonal regions & deep history) |
| `AgentSdk.Statechart` | `Microsoft.Agents.AI.Workflows` | *(N/A — paradigm mismatch)* | **Keep** first-party | N/A (executor DAG; not a Harel statechart) |
| `Utf8LinePipeReader` + `JsonRpcConnection` | `StreamJsonRpc` | `2.26.154` | **Keep** first-party | NativeAOT-safe push-based numbered-line framing with external journal hooks |
| `AgentSdk.Harness.Acp` | `SvcSystems.AI.AgentClientProtocol` | `1.0.0-alpha.15` | **Keep** first-party | Stable `1.0` NativeAOT-safe release (or official `agentclientprotocol` C# SDK) |
| `AgentSdk.Harness.Claude` | `Anthropic` | `13.25.0` | **Keep** first-party | Official NativeAOT-safe Claude CLI `stream-json` control-protocol + OAuth C# SDK |
| `AgentSdk.Hosting.Processes` | `CliWrap` | `3.12.0` | **Keep** first-party | N/A for core host/holder/sandbox (OS-level primitives + `.NET 11` `InheritedHandles`) |

### Upgrade & Re-evaluation Cadence

- **Continuous (every PR / CI run):** `NuGetAudit` (`mode=all`, `level=low`), `AgentSdk.Architecture.Tests` layer/dependency enforcement, `native-aot-smoke` (`PublishAot=true` zero `IL2xxx`/`IL3xxx` warnings), and [`scripts/verify-oss-hygiene.sh`](../../scripts/verify-oss-hygiene.sh).
- **Quarterly / per minor SDK release:** Re-verify pinned versions in [`Directory.Packages.props`](../../Directory.Packages.props) and check the watchlist rows above against NuGet release notes, license changes, `net10.0;net11.0` TFMs, and NativeAOT annotations.
- **Event-driven:** Trigger an immediate ADR amendment (`0002-...` or superseding section) when any watchlist item crosses its stated re-evaluation trigger (e.g., `XState 1.0`, official ACP C# `1.0`, or an official Claude Agent SDK).
- **Post-adoption verification:** Any adopted replacement must pass all 7 `TUnit` suites on `net10.0` and `net11.0`, Linux NativeAOT smoke, package validation (`scripts/verify-packages.sh`), and `docs/10-implementation-tracker.md` baseline sync before closing the evaluation issue.
