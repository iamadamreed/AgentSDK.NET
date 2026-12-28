# ADR 0003: Public API Design, Agnostic Parity, and Automated Contract Guardrails

- **Status:** Accepted
- **Date:** 2026-12-28
- **Related:** [ADR 0001](0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md), [ADR 0002](0002-behavior-tree-composites-and-source-generation.md), [02 · Architecture & Layer Boundaries](../02-architecture-and-layers.md), [CLAUDE.md](../../CLAUDE.md)

---

## 1. Context

Following Milestone 12, AgentSDK.NET transitioned from foundation-building to **consumer-driven growth**: downstream applications adopt `AgentSdk.*` for real multi-harness workloads and surface legitimate gaps across streaming deltas, error diagnostics, multimodal MCP, launch policies, and provider settings.

Commit `6dda8e5` demonstrated both the value and the drift hazards of consumer-driven feature intake when no automated contract guardrails exist:

1. **Single-CLI wire concepts leaked onto Ring 0 contracts:** Provider-specific names (`CliMaxTurns`, `CliMaxBudgetUsd`, `RawSubtype`, `ApiErrorOrigin`, `ProviderSettingsJson`) landed flat on `AgentSessionOptions`, `TurnEvent`, `TurnResult`, `NatsSessionCreateRequest`, and `session.proto` instead of being modeled as model-agnostic abstractions (`MaxStepsPerTurn`, `DisableBuiltInTools`, `TurnDiagnostics`, `ProviderOptionsJson`).
2. **Capabilities outpaced cross-harness parity:** Single-driver boolean flags proliferated on `AgentCapabilities` without recording an explicit exception rationale or ensuring at least two of the three concrete harnesses support each capability.
3. **Asymmetric client surfaces & `RS0026` drift:** Concrete-only overloads appeared on `DirectAgentClient` with `#pragma warning disable RS0026`, breaking strict surface symmetry across `IAgentClient` implementations (`DirectAgentClient`, `NatsAgentClient`, `FakeAgentClient`).
4. **Consumer terminology entered OSS artifacts:** Downstream consumer codenames appeared in commit metadata, test file names, and documentation instead of generic SDK terminology.
5. **Four-way wire drift risk:** Adding a field to a Ring 0 DTO requires synchronized updates across `PublicAPI.Unshipped.txt`, source-generated `JsonSerializerContext` metadata, `AgentSdk.Nats` RPC envelopes, and `agentsdk/session/v1/session.proto`.

This ADR establishes a binding **6-step Consumer Feature Intake & API Design Rubric**, a **Ring-Placement Decision Tree**, **Architectural Red Lines**, a **Pre-Merge Governance Checklist**, and **permanent automated enforcement** in `tests/AgentSdk.Architecture.Tests/PublicContractGuardrailTests.cs`.

---

## 2. Consumer Feature Intake & API Design Rubric (6 Steps)

Every new public type, option property, event field, capability flag, or client method must pass all six steps **before** implementation begins:

### Step 1 — Job-to-be-Done Extraction
- Translate the consumer's request from a CLI flag or vendor JSON knob into the underlying **model-agnostic job-to-be-done** (e.g., *"cap internal model/tool steps per turn"* -> `MaxStepsPerTurn`, **not** `--max-turns` -> `CliMaxTurns`; *"strip built-in provider tools"* -> `DisableBuiltInTools`, **not** `--tools ""` -> `ExplicitToolSet`).
- Strip downstream consumer codenames from proposed identifiers, XML docs, test names, and comments.

### Step 2 — The 3-Harness Rule
- Evaluate how the proposed concept behaves across all three first-party harnesses (**Claude**, **Antigravity**, and **Grok**):
  - **Supports >= 2 of 3 drivers:** Eligible for a first-class Ring 0 property or `AgentCapabilities` flag.
  - **Supports 1 of 3 drivers (strategic cross-cutting feature):** Requires an explicit ADR exception note and allowlist entry in `PublicContractGuardrailTests` (currently only `SupportsAudio`, `SupportsStructuredOutput`, and `SupportsFallbackModel`).
  - **Single-vendor quirk or opaque config blob:** Keep inside the concrete `AgentSdk.Harness.<Vendor>` driver options or behind the keyed `ProviderOptionsJson` dictionary — never flatten it onto Ring 0 contracts.

### Step 3 — Capabilities Over Escape Hatches
- Expose explicit typed concepts + `AgentCapabilities.Supports*` discovery rather than untyped `*RawJson`, `object`, or `JsonElement` escape hatches on Ring 0 options or event contracts.
- Never force callers to type-switch on driver implementations or inspect vendor strings to know whether a feature is active.
- Keep `TurnEvent` and `TurnResult` lean by grouping structured diagnostic/error metadata inside `TurnDiagnostics` rather than flattening vendor-specific error fields at the root level.

### Step 4 — Ring-Placement Decision Tree
- Place the feature in the **outermost** ring that cleanly owns the concern (see Section 3).
- Do not promote transport-specific, host-specific, or consumer-workflow concerns inward into `AgentSdk.Abstractions`.

### Step 5 — 4-Way Wire & PublicAPI Sync Rule
Whenever a Ring 0 session/event/turn contract changes, update all four surfaces **atomically in the same PR**:
1. **`PublicAPI.Unshipped.txt`** (every affected `src/` project, identical across `net10.0` and `net11.0`).
2. **Source-generated `JsonSerializerContext`** (`AgentSdkJsonContext`, `NatsJsonContext`, etc.) keeping **`Options.Converters.Count == 0`** (`CanUseSerializeHandler == true`; place custom converters on properties/types, never context-level).
3. **`AgentSdk.Nats`** RPC envelopes and mappers (e.g., `NatsSessionCreateRequest` bidirectional parity with `AgentSessionOptions`, and `NatsAgentClient` / `WorkerSessionRpcServer` pass-through).
4. **Protobuf contract** (`src/AgentSdk.Serialization.Protobuf/Protos/agentsdk/session/v1/session.proto` + mappers + wire-compatibility tests) whenever the contract is represented in `agentsdk.*.v1`.

### Step 6 — Probe Ground Truth
- Any new claim about a CLI binary flag, wire frame, hook event, or error shape must be backed by a reproducible scratch-isolated probe or scrubbed golden fixture under `tests/AgentSdk.Harness.Tests/Fixtures/`.
- Tag unverified assumptions `[NEEDS-PROBE]` and do not commit speculative production parsing for unprobed frames.

---

## 3. Ring-Placement Decision Tree

```text
Start: Where does the new feature / type / option belong?
│
├─ Is it specific to a single downstream app's UX, DB, or business rules?
│  └─ YES ──► Downstream consumer adapter (outside AgentSDK.NET)
│
├─ Does it depend on NATS, Protobuf, DI, ASP.NET, Microsoft.Extensions.AI,
│  or a standalone worker daemon?
│  └─ YES ──► Ring 2: Optional Feature Library
│             (AgentSdk.Nats / .Worker / .Serialization.Protobuf /
│              .Extensions.AI / .Extensions.DependencyInjection / .Testing)
│
├─ Does it expose a vendor-specific CLI flag, hook dialect, or settings schema
│  used by only ONE harness?
│  └─ YES ──► Ring 0 Concrete Driver
│             (AgentSdk.Harness.Claude / .Antigravity / .Grok)
│             (or keyed entry in ProviderOptionsJson if caller-supplied)
│
├─ Does it handle OS processes, stdio framing, sandboxing, holders, or JSON-RPC?
│  └─ YES ──► Ring 0 Hosting: AgentSdk.Hosting.Processes
│
├─ Is it a model-agnostic capability, event, identifier, error, or contract
│  shared by >= 2 harnesses (with zero external package dependencies)?
│  └─ YES ──► Ring 0 Contracts: AgentSdk.Abstractions
│             (apply 4-Way Sync Rule: PublicAPI + STJ + NATS + Protobuf)
│
└─ Is it model-agnostic higher-level orchestration, tool packs, permissions,
   session runtime, stage gates, behavior trees, or work queues?
   └─ YES ──► Ring 1: Model-Agnostic Primitive
              (AgentSdk.Capabilities / .Mcp / .Session /
               .StageGates / .BehaviorTree / .WorkQueue)
```

---

## 4. Architectural Red Lines

The following patterns are **prohibited** without a superseding ADR:

1. **No untyped escape hatches on Ring 0 options/events:** Do not add `*RawJson`, `object`, `JsonElement`, `JsonNode`, or `JsonDocument` properties to `AgentSdk.Abstractions` public contracts.
2. **No single-CLI wire fields flat on `TurnEvent` or `TurnResult`:** Group structured error/diagnostic details under `TurnDiagnostics` and keep vendor-specific metadata inside `TurnDiagnostics.ProviderMetadata`.
3. **No downstream consumer codenames in `src/`, test names, or XML docs:** Keep the SDK domain-neutral and OSS-pure (use generic names like `dotnet-expert`, `pr-reviewer`, `gateway`, `worker-1`).
4. **No concrete-only `IAgentClient` overloads or unnecessary `RS0026` suppressions:** `DirectAgentClient` and `NatsAgentClient` must maintain strict interface symmetry with `IAgentClient` + `IAsyncDisposable`. Do not bypass `PublicApiAnalyzers` (`RS0016`/`RS0017`/`RS0022`/`RS0024`/`RS0025`/`RS0026`/`RS0027`/`RS0036`/`RS0037`) except for the minimal explicitly justified allowlist verified by CI.
5. **No `IL*` or `[UnconditionalSuppressMessage]` AOT/trim suppressions:** All libraries remain `IsAotCompatible=true` with `JsonSerializerIsReflectionEnabledByDefault=false` and context-level `Converters.Count == 0`.
6. **No Rings 0–1 leakage of transport or sibling-driver dependencies:** Enforced continuously by `ProjectGraphTests` and `ArchitectureBoundaryTests`.

---

## 5. Pre-Merge Governance Checklist

This checklist aligns 1:1 with [`.github/PULL_REQUEST_TEMPLATE.md`](../../.github/PULL_REQUEST_TEMPLATE.md):

- [ ] **Job-to-be-done & naming:** Public names are model-agnostic (no `Cli*`, vendor names, or downstream consumer codenames in `src/`, test names, or XML docs).
- [ ] **Ring placement & 3-Harness Rule:** Feature resides in the outermost owning ring; any new `AgentCapabilities.Supports*` flag is supported by `>= 2/3` concrete drivers or explicitly allowlisted in ADR 0003.
- [ ] **No escape hatches or flat vendor fields:** No `JsonNode`/`JsonElement`/`JsonDocument` in `AgentSdk.Abstractions`; no single-CLI wire fields flattened onto `TurnEvent`/`TurnResult`.
- [ ] **4-Way Wire & PublicAPI Sync:** `PublicAPI.Unshipped.txt`, `JsonSerializerContext` (`Converters.Count == 0`), `AgentSdk.Nats` envelopes (`NatsSessionCreateRequest` parity), and `session.proto` + mappers updated together as applicable.
- [ ] **Strict client symmetry & analyzer hygiene:** No concrete-only `IAgentClient` overloads, no unapproved `#pragma warning disable RS00*`, and no `#pragma warning disable IL*` / `[UnconditionalSuppressMessage]`.
- [ ] **Conformance & probe evidence:** New CLI/wire behavior backed by scrubbed fixtures; any new concrete `IHarnessDriver` has a `HarnessConformanceSuite<TDriver>`.

---

## 6. Automated Enforcement Mapping

All guardrails below run automatically on every PR inside `tests/AgentSdk.Architecture.Tests/PublicContractGuardrailTests.cs` (complementing `ProjectGraphTests`, `ArchitectureBoundaryTests`, and CI jobs in [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml)):

| Test Method (`PublicContractGuardrailTests`) | What It Enforces | Minimal Explicit Allowlist (Fails on Stale Entries) |
|---|---|---|
| `NonHarness_Public_Apis_Must_Not_Leak_Vendor_Or_Cli_Symbols` | Scans exported types/members in `Abstractions`, `Capabilities`, `Session`, `Mcp`, `Nats`, `Worker` for `Cli(?!ent)`, `Claude`, `Grok`, `Antigravity`, `Agy`, `RawSubtype`, `ApiErrorOrigin`, `ProviderSettings`, and downstream consumer codenames. | `AgentProviderId.{Claude,Antigravity,Grok}`, `CliNotFoundException` (+ members), `AgentErrorCode.CliNotFound`, `ClaudeMarkdownImporter` (+ `RewriteClaudeSkillPaths`), `NatsLeaseManager.*AntigravityExecutionMutex*`. |
| `Abstractions_Public_Contracts_Stay_Protocol_And_Serialization_Agnostic` | Rejects `JsonNode`/`JsonElement`/`JsonDocument` in `AgentSdk.Abstractions` public signatures and `Ndjson`/`StreamJson`/`Acp`/`Nats`/`JetStream`/`Protobuf`/`_meta` tokens. | None. |
| `AgentClient_Implementations_Must_Maintain_Strict_Interface_Symmetry` | Verifies `DirectAgentClient` and `NatsAgentClient` expose zero extra public instance methods/properties beyond `IAgentClient` + `IAsyncDisposable`, and `FakeAgentClient` exposes exact interface method signatures with zero extra interface-method overloads. | Test-double setup/inspection helpers on `FakeAgentClient` only (`IsDisposed`, `*Handler`, `RunRequests`, `StreamRequests`, `CreatedSessionOptions`, `Enqueue*`). |
| `AgentCapabilities_Must_Follow_CrossHarness_Discipline` | Verifies all `AgentCapabilities` properties are `bool Supports*` and `>= 2` of 3 concrete drivers (`ClaudeHarnessDriver`, `AntigravityHarnessDriver`, `GrokHarnessDriver`) report `true`. | `SupportsAudio`, `SupportsStructuredOutput`, `SupportsFallbackModel`. |
| `AgentSessionOptions_And_NatsSessionCreateRequest_Must_Maintain_Field_Parity` | Enforces exact bidirectional property parity between `AgentSessionOptions` and `NatsSessionCreateRequest`. | Rename map: `Agent<->AgentSlug`, `ProviderOverride<->PreferredProvider`, `AccountId<->PreferredAccountId`; NATS-only: `ClientId`. |
| `Ring0_And_Ring1_Contracts_Must_Not_Suppress_PublicApi_Analyzers` | Scans `src/**/*.cs` (excluding `bin/`/`obj/`) for `#pragma warning disable RS00(16|17|22|24|25|26|27|36|37)` and verifies `src/Directory.Build.props` only suppresses `RS0041`. | `src/AgentSdk.Harness.Claude/ClaudeHarnessDriver.cs`, `src/AgentSdk.Hosting.Processes/Rpc/JsonRpcConnection.cs`, `src/AgentSdk.Mcp/ICustomMcpTool.cs`. |
| `JsonSerializerContexts_Must_Have_Zero_Context_Level_Converters` | Reflects over all `JsonSerializerContext` subclasses across `src/` assemblies and asserts `Default.Options.Converters.Count == 0`. | None. |
| `Every_Concrete_Harness_Driver_Must_Have_A_Conformance_Test_Suite` | Scans `tests/AgentSdk.Harness.Tests/*.cs` for `HarnessConformanceSuite<TDriver>` and asserts every non-abstract `IHarnessDriver` in `AgentSdk.Harness.{Claude,Antigravity,Grok}` is covered. | None. |

Additional CI gates:
- **`hygiene-and-format`:** Gitleaks secret scan, `./scripts/verify-oss-hygiene.sh` (including relative markdown link checks across `README.md`, `CLAUDE.md`, `CONTRIBUTING.md`, `docs/*.md`, `docs/adr/*.md`, `templates/**/README.md`, `deploy/**/README.md`), `verify-skills-lock.py`, and `dotnet format whitespace`.
- **`build-test-pack` (`ubuntu-24.04`, `macos-15-intel`, `windows-latest`):** `TreatWarningsAsErrors=true`, `PublicApiAnalyzers`, `BannedApiAnalyzers`, `EnablePackageValidation=true`, `./scripts/verify-packages.sh`, and full `TUnit` suites.
- **`native-aot-smoke`:** Linux `PublishAot=true` build & execution of `samples/AgentSdk.AotSmoke`.
