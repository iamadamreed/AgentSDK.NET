# CLAUDE.md

Standing engineering rules for contributors and coding agents working in **AgentSDK.NET**.

---

## 1. First Principles — Assume Nothing, Prove Everything

- Every load-bearing claim about a CLI binary (`claude`, `agy`, `grok`), protocol frame, flag, or NATS server behavior must be grounded in a primary source or a reproducible local probe with recorded evidence.
- All initial Milestone 0 protocol probes (`P-01`–`P-05`) are **`[CONFIRMED]`** in [docs/01-charter-and-first-principles.md](docs/01-charter-and-first-principles.md) (with 7 scrubbed golden fixtures committed under `tests/AgentSdk.Harness.Tests/Fixtures/`). For any **future** unverified assumption or protocol detail, tag it `[NEEDS-PROBE]` and never build production code silently on top of unverified CLI behavior.
- Never conflate design proposals with verified vendor behavior.

## 1b. Open-Source (OSS) Purity — Zero Internal or Personal References

- This repository is intended for **open-source release**. Never commit company names, internal service codenames, personal names, internal domains, private IP addresses, vault/organization UUIDs, or absolute developer workstation home paths in code, comments, tests, golden fixtures, or documentation.
- Use generic, self-explanatory examples everywhere (`dotnet-expert`, `pr-reviewer`, `security-auditor`, `postgres-mcp`, `db-inspector`, `bitwarden` CLI wrapper, `gateway`, `worker-1`).

## 2. Agnostic Parity Over Vendor Bloat

- Keep every harness driver lean (~250–350 lines): isolated launch, `Warm`/`Sleep`/`Resume`/`Fork`, `Cancel`, standard MCP attachment, and normalized NDJSON/ACP event streaming.
- Do **not** couple workflows, capabilities, or core contracts to proprietary vendor `_meta` extensions (e.g., `_x.ai/*` question/plan/hook RPCs, Claude-only hook dialects, or vendor-specific subagent messaging) when standard Worker HTTP MCP + `BehaviorTree` + `StageGate` achieves full cross-model parity.
- Keep **token- and RAM-critical lifecycle verbs** (`Warm`, `Sleep`, `Resume`, `Fork`, `Cancel`) first-class because they directly govern prompt-cache reuse and worker density.

## 2b. Universal Agents, Skills, MCP & Tooling Parity

- Author **Agents** (`dotnet-expert`, `pr-reviewer`), **Skills** (`bitwarden`, `agentskills.io` repositories), **MCP server specs**, and **Tool capabilities** once in `AgentSdk.Capabilities` — never fork separate vendor copies per CLI.
- Always materialize bundles into `<sessionConfigDir>` with **zero files written inside the target git working tree**.
- **Claude Code skill staging rule:** Stage pure skills under isolated `$CLAUDE_CONFIG_DIR/skills/<name>/SKILL.md` rather than `--plugin-dir`. In Claude Code `2.1.292+`, plugin mods loaded via `--plugin-dir` can override `--settings` `PreToolUse` hooks and `permissions.deny` rules unless restrictive `--managed-settings` is also enforced.
- Double-enforce `ToolCapability` rules: prune disallowed tools at launch **and** evaluate every runtime permission callback (`can_use_tool` / `session/request_permission`) through the shared C# `IPermissionPolicy` chain.
- Always strip or normalize vendor-only skill syntax (`!`command`` preprocessors, hardcoded `.claude/skills/...` paths) on import so skills remain portable and prompt-cache-stable across all three harnesses.
- **Grok `externalCompat` isolation:** `grok 1.0.116` enables `claude` and `cursor` user compatibility by default (`grok inspect --json`), which pulls host `~/.claude`/`~/.grok` hooks into un-isolated runs. Always isolate both `HOME` and `GROK_HOME` for every worker session and probe.

## 2c. Consumer Feature Intake, Ring Placement & API Discipline

Follow [ADR 0003](docs/adr/0003-public-api-design-and-agnostic-parity-guardrails.md) whenever adding or modifying public contracts, options, events, capabilities, or client methods:

- **6-step intake rubric:** Extract the model-agnostic job-to-be-done first (never mirror raw CLI flags like `CliMaxTurns` onto Ring 0), apply the **3-Harness Rule** (`>= 2/3` drivers support it, or explicit ADR exception), prefer typed `AgentCapabilities.Supports*` over `*RawJson`/`JsonElement`/`object` escape hatches, place code in the outermost owning ring, and ground new CLI/wire behavior in scratch-isolated probes or scrubbed fixtures.
- **4-Way Wire & PublicAPI Sync Rule:** Keep `PublicAPI.Unshipped.txt`, source-generated `JsonSerializerContext` (`Options.Converters.Count == 0`), `AgentSdk.Nats` envelopes (`NatsSessionCreateRequest` bidirectional parity with `AgentSessionOptions`), and `agentsdk/session/v1/session.proto` + mappers synchronized in the same PR.
- **Zero downstream consumer codenames & strict symmetry:** Never put downstream consumer codenames in `src/`, test names, or XML docs. Maintain exact `IAgentClient` symmetry across `DirectAgentClient` and `NatsAgentClient` (no concrete-only overloads or unapproved `#pragma warning disable RS00*`). Enforced automatically by `tests/AgentSdk.Architecture.Tests/PublicContractGuardrailTests.cs`.

## 3. Strict Modular Boundaries (NATS Is a Feature Library)

- Core Ring 0 and Ring 1 packages — `AgentSdk.Abstractions`, `AgentSdk.Hosting.Processes`, `AgentSdk.Harness.*`, `AgentSdk.Mcp`, `AgentSdk.Capabilities`, `AgentSdk.Session`, `AgentSdk.StageGates`, `AgentSdk.BehaviorTree`, and `AgentSdk.WorkQueue` — must **NEVER** reference `NATS.Net` (or any `NATS.*` package), database drivers, or sibling concrete harness drivers.
- Ring 2 `AgentSdk.Testing` (reusable test doubles, `InMemoryHarnessDriver`, fault-injecting process hosts, and fixtures) must similarly **never** reference `NATS.*`, concrete harnesses, or test frameworks.
- All Rings 0–1 behaviors must be 100% unit- and integration-testable in-memory with zero external broker or daemon running.
- Layer dependency rules are enforced automatically by `ArchitectureTests` (see [docs/02-architecture-and-layers.md](docs/02-architecture-and-layers.md)). Any PR that weakens an architectural boundary check must explain why in review.

## 4. Agents Never Grade Their Own Homework

- Enforce security boundaries, tool/bash allowlists and denylists, protected paths, subagent depth/fanout/hop budgets, and spending caps in **deterministic code outside the LLM**, never solely in prose system prompts.
- Enforce stage transitions through `IStageGate` checks (build, test, diff/ratchet, schema, cross-model review, risk-triggered human approval) executed outside the builder agent process.
- **Git host safety:** Clone per-agent workspaces with `git clone --no-local --reference <mirror>` (never linked worktrees). Any host-side `git` command run against an agent-writable working tree must pass `-c core.hooksPath=/dev/null -c core.fsmonitor=false` (and M5.3 full hardening: `core.symlinks=false`, `safe.bareRepository=explicit`, `protocol.file.allow=never`, `protocol.ext.allow=never`, `diff.external=`, `core.pager=cat`, `credential.helper=`, `GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_GLOBAL=/dev/null`, or an isolated runner-owned `GIT_DIR`).
- **Process containment, watchdogs & SSRF hygiene:** Treat `IProcessHost` as a supervisor and security boundary — never add unbounded stdio/control channels, drop `ProcessExitedCommand` under load, disable core-dump prevention (`RLIMIT_CORE=0` / `PR_SET_DUMPABLE=0`), follow unverified symlinks across workspace boundaries, or allow redirects/private/IMDS IP egress in `McpGateway`. Never silently fall back to unsandboxed execution when a sandbox policy requires isolation.
- Fail closed: missing permission rules, unknown stream limits (`0` instead of explicit value or `FabricLimits.Unlimited`), missing `tools/call` `params.name` under a `ToolFilter`, or conflicting JetStream/KV revisions must throw/reject rather than proceed permissively.

## 5. Compute, Token & JetStream Discipline

- **Preserve prompt caches across `Resume` and `Fork`:**
  1. Freeze the rendered `SystemPrompt` verbatim at session creation (no volatile timestamps or changing headers ahead of history).
  2. Emit MCP tool definitions and JSON Schema properties in **deterministic lexicographically sorted order** on every reconnect.
  3. Preserve sticky `AccountId` affinity and canonical workspace slot paths across `Resume` and `Fork`.
  4. **Fork `<5m` cache window:** Claude main subscription sessions use a `1h` cache TTL, whereas **forks and subagents use only a `5m` TTL**. Dispatch forked children immediately in the `p1` priority lane within the warm window.
  5. Record `CacheReadRatio` on every `UsageObservedEvent` and emit a `cache.miss_on_resume` notice if cache reads unexpectedly drop to zero after turn 1.
- **Zero idle CLI RAM via Yield-and-Hibernate:** Whenever a session parks on `ask_human`, `submit_plan`, `await_subagents`, an idle timer, or a rate-limit window, durably record the wait, exit the CLI process cleanly (`0 MB RAM`), and wake later via `Resume(vendorSessionId)`.
- **Deterministic background task handling:** Set `CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1` for automated factory stages so harnesses do not emit premature `idle` states while background shell commands continue running.
- **NATS JetStream operational rules (`AgentSdk.Nats`):** Always set explicit `DuplicatesWindow > 0` (sourced streams default to `0`); run an explicit `10s AckProgress` timer loop in workers (no NATS SDK auto-heartbeats); handle `$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES` + `Term` so poison messages never stall consumers; propagate W3C `traceparent` **and** `baggage` explicitly across Core NATS and JetStream pull consumers.

## 6. Probe & Test Hygiene on Developer Machines

- **Scratch-isolate every CLI probe and live test:** Always point `HOME`, `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `XDG_CACHE_HOME`, `CLAUDE_CONFIG_DIR`, `GROK_HOME`, and `agy --app-data-dir` / `--gemini-dir` at a temporary directory. **Never** read, write, or mutate `~/.claude`, `~/.grok`, or `~/.gemini`.
- **NATS CLI safety:** Always pass `--no-context` (or an isolated `XDG_CONFIG_HOME`) plus an explicit `-s nats://127.0.0.1:<port>` when running the `nats` CLI in tests so commands never hit a developer's default context.
- **Zero secrets in `argv`, logs, or commits:** Pass credentials via file descriptors (Unix) or `0600` restricted temporary files inside the isolated session directory. Never log, print, or embed tokens, keys, or credential paths containing secrets.
- **Case-insensitive filename hazard:** Never create files named `AGENTS.md`, `CLAUDE.md`, or `GEMINI.md` (in any letter case) inside `docs/` or subdirectories — case-insensitive filesystems cause coding CLIs to auto-load them as live instructions. Use numbered descriptive names (`docs/01-...md`).
- **Telemetry & remote sessions stay off by default:** Every harness driver must pass explicit vendor opt-out flags/env vars so tests and workers never phone home or start vendor-hosted cloud sessions.
- **Cheapest-model subscription guardrails for live tests:** Opt-in authenticated live probes (`AuthenticatedLiveProbeTests`) are gated on `AGENTSDK_RUN_LIVE_AUTH_PROBES=1` and skipped by default. Always run live smoke/probe checks against the cheapest supported model per provider (`haiku` for Claude, `gemini-helium` / `gemini-4-hydrogen` for Antigravity, `grok-4.5` @ `low` reasoning effort for Grok) — **never** `grok-4.7-build-fast`.

## 7. Build, Runtime & Tooling Conventions

See [docs/09-dev-tooling-skills-and-best-practices.md](docs/09-dev-tooling-skills-and-best-practices.md) for the complete version-pinned stack.

- **Solution & targets:** `AgentSDK.slnx` multi-targeting `net10.0;net11.0` with `UseArtifactsOutput=true`, `Nullable=enable`, `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, `AnalysisLevel=10.0-recommended` (not unpinned `latest-all`), `IsAotCompatible=true`, `Directory.Packages.props` (`CentralPackageTransitivePinningEnabled=true`, `NuGetAuditMode=all`), built-in SDK SourceLink (`.snupkg`, no `Microsoft.SourceLink.GitHub`), and `.NET 11` `NU1510`-safe conditional `PackageReference`s (`Condition="'$(TargetFramework)' != 'net11.0'"`).
- **Serialization & API governance:** Use `[JsonSerializable]` source-generated `System.Text.Json` contexts (`JsonSerializerIsReflectionEnabledByDefault=false`) with `Options.Converters.Count == 0` (`CanUseSerializeHandler == true`) across `AgentSdkJsonContext`, `BehaviorTreeJsonContext`, and `NatsJsonContext` (place custom set/ID converters on properties/types, never context-level), context-first `SystemTextJsonAgentSerializer` (`SkipValidation = true` + `DefaultTypeInfoCache<T>` + pooled `[ThreadStatic] Utf8JsonWriter`), bare-string `[StronglyTypedId]` wire contracts (`IStronglyTypedId<TSelf>`, `TryParseUtf8`, generic `StronglyTypedIdJsonConverter<TId>`, and same-assembly `JsonSerializerContext` diagnostic `AGID002` via `gen/AgentSdk.Identifiers.SourceGenerator`), compile-time `[GeneratedMcpToolPack]` schemas + single-pass ordinal `[JsonPropertyOrder]` DTOs + zero-DOM `McpJsonRpcHeaderScanner` (`gen/AgentSdk.Mcp.SourceGenerator`), compiled `[GeneratedBehaviorTree]` guard lowering (`gen/AgentSdk.BehaviorTree.SourceGenerator`), typed `WorkItemPayloadSerializer` / `AgentWorkItemExecutor(TypedWorkItemHandlers, ...)`, bounded `stackalloc` (`<= 512 B`, hoisted outside loops, `ArrayPool<T>` fallback with clear-on-return for reference arrays), `PublicApiAnalyzers` (`PublicAPI.Shipped.txt`), `EnablePackageValidation=true`, and `BannedApiAnalyzers` (`BannedSymbols.txt` banning `DateTime.Now`/`DateTimeOffset.Now`, `Thread.Sleep`, reflection `JsonSerializer`, and `Process.Start` outside `AgentSdk.Hosting.Processes`).
- **High-perf I/O & concurrency:** Prefer `System.IO.Pipelines` + `SequenceReader<byte>` + `Utf8JsonReader`/`Utf8JsonWriter` over `StreamReader.ReadLineAsync()`, bounded `Channel<T>` single-writer actors, `System.Threading.Lock`, `Interlocked.Exchange`/`Volatile.Read` immutable snapshots, and `TimeProvider` everywhere (`FakeTimeProvider` in tests).
- **Testing, coverage & architecture checks:** `TUnit` on `Microsoft.Testing.Platform` v2 (`<OutputType>Exe</OutputType>`, `[InheritsTests]` for generic conformance suites), `AgentSdk.Testing` for reusable fakes/in-memory harness drivers, `eng/coverage.settings.xml` (`--coverage-settings eng/coverage.settings.xml`) for merged hand-written Cobertura coverage (excluding generated code and `[ExcludeFromCodeCoverage]`), `JsonNode.DeepEquals` golden wire fixtures (avoid commercial-fee `Verify` v33+), `TngTech.ArchUnitNET` **plus** `.csproj`/`project.assets.json` dependency-graph checks.
- **Official dev skills & supply-chain hygiene:** Vendor pinned MIT skills from verified official orgs (`dotnet/skills`, `thomhurst/TUnit`, `statelyai/skills`, `github/awesome-copilot`) under `.agents/skills/` with `.claude/skills -> ../.agents/skills`; never install unverified `skills.sh` listings.
- **Identifiers & git policy:** Validate all NATS-safe value objects (`SessionId`, `RunId`, `WorkerId`, `ClientId`, `AccountId`, `AgentProviderId`) with `^[A-Za-z0-9_-]{1,64}$`. Do not commit or push unless explicitly requested by the maintainer.
- **Release Notes Standard:** Every `v*` release must have a curated, OSS-pure summary paragraph and categorized highlights in [CHANGELOG.md](CHANGELOG.md) before tagging (no bare `--generate-notes` / compare-link-only GitHub Releases). Enforced fail-closed by `scripts/extract-release-notes.py`, `scripts/verify-oss-hygiene.sh`, and `.github/workflows/publish.yml`.
