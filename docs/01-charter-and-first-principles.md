# 01 · Charter & First Principles

This document establishes the design thesis, agnostic-parity target, `.NET 10 / .NET 11` runtime rationale, verified CLI/SDK ground truth, open protocol probes, and explicit non-goals for **AgentSDK.NET**.

---

## 1. Why AgentSDK.NET Exists

Existing agent wrappers sit at two extremes that break down when scaling to a multi-host software factory:

1. **Single-process, single-vendor wrappers:** Tightly coupled to one CLI harness, storing session state and event sequences in memory inside the web/chat process, hitting single-host memory and concurrency ceilings, and relying on prose prompt guardrails under permissive execution modes.
2. **Heavy orchestration platforms:** Force teams to adopt opinionated databases, broker topologies, or proprietary cloud control planes just to run composable coding agents across multiple providers and hosts.

**AgentSDK.NET** provides clean, orthogonal, open-source `.NET 10 / .NET 11` (`net10.0;net11.0`) primitives built from first principles:
- **NATS is an optional feature library** — never baked into core session, capability, MCP, gate, or orchestration logic.
- **All three coding CLIs** (**Claude Code**, **Antigravity (`agy`)**, **Grok Build (`grok`)**) sit behind one lean, uniform contract so software-factory workflows can mix models freely across hosts.
- **Universal capability parity** — author agents, skills, MCP specs, and tool policies once and run them identically on any supported harness.

---

## 2. The Agnostic Parity Spectrum

Every multi-agent SDK chooses where to draw the line between the **vendor CLI** and **SDK-owned primitives**:

```text
Too Crude (PTY Scraping)           Sweet Spot (Agnostic Parity)              Too Brittle (Vendor-Maximalist)
────────────────────────           ────────────────────────────              ───────────────────────────────
Inject raw text into a TUI PTY;    Drive structured headless protocol        Wrap every vendor's private _meta,
scrape ANSI terminal output;       ONLY for turns, streaming, usage,         15+ incompatible hook dialects,
mutate global ~/.claude hooks.     MCP attach, and Warm/Sleep/Resume/Fork.   plan modes, question RPCs,
No turn boundaries, no schemas,    Own ALL collaboration, gates, subagents,  SDK-MCP bridges & rewind internals.
fragile headless execution.        behavior trees & queues in SDK + HTTP MCP. High churn; locked to one vendor.
```

| Dimension | Crude PTY Wrapper | **Agnostic Parity (AgentSDK.NET)** | Vendor-Maximalist Wrapper |
|---|---|---|---|
| **Driver Size per CLI** | Small, but fragile scraper | **~250–350 lines**, public stable protocols | 1,500–3,000+ lines chasing weekly CLI changes |
| **Turn Boundaries & Usage** | Guessed via regex/idle timers | **Exact** structured events + token/cache counts | Exact |
| **Cross-Model `send_message`** | Impossible natively | **First-class** via Worker HTTP MCP + Governor | Fragmented per vendor |
| **Human Gates & Plan Review** | Scrape terminal prompts | **Universal** `ask_human` / `submit_plan` MCP + Yield-and-Hibernate | 3 incompatible RPCs (`AskUserQuestion` vs `_x.ai/*` vs ACP) |
| **Quality Gates** | Prose prompts / global hooks | **Deterministic** `StageGate` outside the LLM + launch allow/deny | Fail-open hook shims with per-CLI bugs |
| **Performance & Token Efficiency** | Keeps heavy TUIs resident | **`Warm` turns + `Sleep` (`0 MB`) + cache-preserving `Resume`/`Fork`** | Similar, but complex per-vendor state machines |
| **Adding a 4th CLI Harness** | New scraping heuristics | **Small ACP or NDJSON adapter**; zero workflow changes | Weeks of mapping proprietary extensions |

---

## 3. Language & Runtime Rationale (`.NET 10 / .NET 11`)

An objective multi-language trade-off analysis explains why **AgentSDK.NET** targets `net10.0;net11.0`:

| Criterion | `.NET 10 / .NET 11` (C# 14/15) Position | Mitigation for Known Trade-Offs |
|---|---|---|
| **MCP & Skills SDK** | **Tier-1 official SDK** (`modelcontextprotocol/csharp-sdk` `v2.5+`) with `2026-07-28` stateless Streamable HTTP, `SEP-2640` Skills extension, and NativeAOT/trim safety. | Thin wrapper adds deterministic sorted JSON schema emission and gateway filtering. |
| **NATS Ecosystem** | Mature official `NATS.Net` (`v2.7+` / `v3.0`) covering Core NATS, JetStream, KV, Object Store, Services, and `Synadia.AuthCallout`. | Explicit `10s AckProgress` timer loop and W3C `baggage` propagation helper in `AgentSdk.Nats`. |
| **Type & Orchestration Ergonomics** | Strong OOP + pure functional modeling; **C# 15 / `.NET 11`** (GA Nov 2026) adds native `union` types and `closed` hierarchies for exhaustive Behavior Tree/event matching, paired with a bundled Roslyn source generator (`[GeneratedBehaviorTree]`) for zero-allocation NativeAOT struct reducers. | Multi-target `net10.0;net11.0` so `.NET 10` hosts consume packages today. |
| **Inner Build/Test Loop** | Fast JIT + `Microsoft.Testing.Platform` (MTP) embedded test runner removes VSTest overhead. | Run `PublishAot=true` only in Linux CI release pipelines — never inside fast agent verify loops or cross-OS from macOS (cross-OS NativeAOT is not supported). |
| **OS Process & Sandbox Control** | `ProcessStartInfo` lacks `fork()`/`pre_exec` and native Linux `unshare`/`setns`. | Isolate Linux sandboxing behind `IProcessHost` by delegating to standard `bwrap` + `pasta` (or an optional standalone native helper binary). |
| **Polyglot Interoperability** | Teams running Go, Rust, Swift, or TypeScript services cannot link C# assemblies in-process. | Optional `AgentSdk.Serialization.Protobuf` exposes versioned Protobuf v3 wire contracts over NATS. |

---

## 4. Verified Ground Truth (`[CONFIRMED]`, 2026-12-23)

All entries below were verified against public specifications, official repositories, and scratch-isolated local CLI probes (`HOME`, `GROK_HOME`, `CLAUDE_CONFIG_DIR`, `XDG_*`, `TMPDIR`):

| Component | Version / Source | Status | Verified Capabilities & Facts |
|---|---|---|---|
| **.NET Toolchains & Core SDKs** | `.NET SDK 10.0.x` & `11.0.x` (C# 14/15 GA), `NATS.Net 2.7+`, `ModelContextProtocol` C# SDK `v2.5+` | `[CONFIRMED]` | `MCP 2026-07-28` standardized remote MCP on **stateless Streamable HTTP** (`Stateless = true`) and `SEP-2640` (`io.modelcontextprotocol/skills`). Official Tier-1 MCP SDKs exist for TypeScript, C#, and Go; `csharp-sdk` is NativeAOT/trim-safe. |
| **ACP SDK Ecosystem** | Agent Client Protocol v1 stable + v2 preview RFDs | `[CONFIRMED]` | Official Tier-1 ACP SDKs exist for TypeScript and Rust; Go and C# rely on community packages or lean JSON-RPC 2.0 over stdio (`System.Text.Json` source-gen / `StreamJsonRpc`). Keeping our ACP surface to 6 core verbs avoids third-party SDK churn. |
| **Agent Skills Standard** | `agentskills.io` (`SKILL.md` YAML + Markdown) | `[CONFIRMED]` | Widely adopted (`name <= 64`, `description <= 1024`, `compatibility <= 500`), but zero-edit portability breaks on discovery directories (`.agents/skills/` vs `.claude/skills/` vs `.gemini/skills/` vs `.grok/skills/`) and vendor frontmatter (`allowed-tools`, `context: fork`, `!`cmd``). |
| **Claude Code (`claude`)** | `2.1.357` (CLI help + live scratch probes) | `[CONFIRMED]` | Bidirectional NDJSON (`-p --input-format stream-json --output-format stream-json --verbose --include-partial-messages`), `--session-id <uuid>`, `--resume <id>`, `--fork-session`, `--model`, `--effort`, `--json-schema`, `--mcp-config --strict-mcp-config`, `--allowedTools`/`--disallowedTools`, `--permission-prompt-tool stdio`, FD credentials (`CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR`), and opt-outs (`CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`, `DISABLE_TELEMETRY=1`, `DISABLE_AUTOUPDATER=1`, `ENABLE_CLAUDEAI_MCP_SERVERS=false`). **Key operational facts:** (1) headless `claude -p` does **not** load MCP-served skills (local disk materialization is mandatory); (2) `--plugin-dir` mods in `2.1.292+` can override `--settings` `PreToolUse` hooks and `permissions.deny` unless `--managed-settings` is set (stage pure skills under isolated `$CLAUDE_CONFIG_DIR/skills/`); (3) main subscription sessions use a **`1h` prompt-cache TTL**, while **forks and subagents use only `5m`**; (4) background Bash can leave premature `idle` signals (`CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1` prevents this); (5) resolve the underlying CLI `realpath` against host `HOME` prior to overriding `HOME=<sessionHomeDir>` so wrapper shims referencing `$HOME/.local/bin/*` do not fail with `exit 126`. |
| **Antigravity (`agy`)** | `1.6.3` (**live-probed** `agy acp --stdio --disable-telemetry` + P-01/P-02/P-04/P-05) | `[CONFIRMED]` | Speaks **ACP v1** (`protocolVersion: 1`, `Antigravity ACP Server 1.6.3`). Advertises `loadSession: true`, `sessionCapabilities: {resume, close, load, list, additionalDirectories, fork}` (**`fork` is ACP-only, not in `agy --print`**), `promptCapabilities: {image, audio, embeddedContext}`, `mcpCapabilities: {http: true}` (**no legacy `sse`**), `authMethods: [oauth-personal, gemini-api-key, agent-platform]`. Discovers `skills/<name>/SKILL.md`, `plugins/<name>/plugin.json`, and `skills.json`/`plugins.json` under `~/.gemini/config/` (`24 KB`/file & `20,000`-token rules budget). Built-in tools: `read_file`, `edit_file`, `write_file`, `grep_search`, `find_by_name`, `run_command`, `search_web`, `call_mcp_tool`. **Live wire facts:** `tool_call` emits canonical `name` alongside display `title`; `session/prompt` returns `usage` (`inputTokens`, `outputTokens`, `thoughtTokens`, `cachedReadTokens`, `cachedWriteTokens`, `totalTokens`) and `session/update:usage_update` emits `_meta.antigravity.turnUsage`; `_meta.antigravity.systemPrompt.append` works; cross-host checkpoint restore requires only the single SQLite file **`conversations/<sessionId>.db`** (`session/load` replays 2 updates, `session/resume` replays 0). **Isolation fact:** `--gemini-dir` and `--app-data-dir` are **relative to `HOME`**; setting `HOME=<sessionHomeDir>` keeps 100% of Antigravity state inside `<sessionHomeDir>`. |
| **Grok Build (`grok`)** | `1.0.116` (**live-probed** `grok --no-memory agent --no-leader stdio` + P-03/P-05) | `[CONFIRMED]` | Speaks **ACP v1** (`protocolVersion: 1`). Advertises `loadSession: true`, `sessionCapabilities: {list, resume, close}` + `_x.ai/session/fork` (standard `session/fork` returns `-32601`). **CLI flag grammar:** top-level flags (`--no-memory`, `--disable-web-search`) **must precede `agent`**; agent flags (`--no-leader`, `--model`, `--reasoning-effort`, `--plugin-dir`) **must sit between `agent` and `stdio`**. **Live wire facts:** `_x.ai/session/fork` requires `{sourceSessionId, sourceCwd, newCwd}` and returns `{newSessionId, parentSessionId, chatMessagesCopied, updatesCopied, planStateCopied}`; `session/close` returns `_meta: {"x.ai/closeOutcome": "closed"}`; `session/prompt` emits `_meta.usage` (`costUsdTicks`, `cachedReadTokens`, `cacheCreationTokens`, `reasoningTokens`, `modelUsage`); permission `toolCall` carries real tool names in `_meta["x.ai/tool"].name` (`run_terminal_command`, `web_fetch`, `use_tool` with `rawInput.tool_name` for MCP calls). **Isolation/auth warnings:** `externalCompat` enables `claude`/`cursor` by default (isolate both `HOME` and `GROK_HOME`); `auth_provider_command` requires calling `authenticate` with `methodId: "grok.com"` (invokes external provider, `auth_mode: "External"`); on macOS without `auth_provider_command`, `grok` falls back to system Keychain OIDC credentials even with isolated `HOME`/`GROK_HOME`. |

---

## 5. Milestone 0 Protocol Probes (`[CONFIRMED]`, 2026-12-23)

All five Milestone 0 probes were executed via [`eng/probes/run-milestone0-live-probes.py`](../eng/probes/run-milestone0-live-probes.py) (re-runnable via `AGENTSDK_RUN_LIVE_AUTH_PROBES=1`), with 7 scrubbed golden captures committed under `tests/AgentSdk.Harness.Tests/Fixtures/` and asserted by `Milestone0GoldenFixtureTests`:

| Probe ID | Harness | Status | Verified Result & Golden Fixture |
|---|---|---|---|
| **`P-01`** | `agy acp` (`1.6.3`) | `[CONFIRMED]` | `antigravity-acp-authenticated.golden.json` — `_meta.antigravity.systemPrompt.append` observed (`M0PROBE`), `read_file` tool call (`name` vs display `title`) + `result.usage` + `_meta.antigravity.turnUsage`, `session/fork` (distinct `sessionId`), `session/cancel` (`stopReason: "cancelled"`), `session/close` (`{}`). |
| **`P-02`** | `agy` (`1.6.3`) | `[CONFIRMED]` | `antigravity-acp-authenticated.golden.json` (`p02HeadlessAuth`) — `authenticate` with `methodId: "gemini-api-key"` + `GEMINI_API_KEY` returns `{}`; `methodId: "agent-platform"` requires `GOOGLE_CLOUD_PROJECT` + `GOOGLE_CLOUD_LOCATION` (or `settings.json` `gcp.project`/`gcp.location`) + ADC. |
| **`P-03`** | `grok agent stdio` (`1.0.116`) | `[CONFIRMED]` | `grok-acp-authenticated.golden.json` — `HOME`+`GROK_HOME` isolation verified (`hostHomeLeakedInInspect: false`, `decoyClaudeReferenced: false`); `turn1` returned `PONG` + `_meta.usage`; `_x.ai/session/fork` with `{sourceSessionId, sourceCwd, newCwd}` succeeded returning `newSessionId`; `auth_provider_command` invoked via `authenticate(methodId="grok.com")`; macOS Keychain fallback caveat documented. |
| **`P-04`** | `agy` (`1.6.3`) | `[CONFIRMED]` | `antigravity-checkpoint-restore.golden.json` — Minimal cross-host checkpoint is the single file **`conversations/<sessionId>.db`**; both `session/load` (`2` replay updates) and `session/resume` (`0` replay updates) restored into a fresh scratch `HOME` at the same `cwd` and recalled `CORBINA42`. |
| **`P-05`** | `claude`, `agy acp`, `grok agent stdio` | `[CONFIRMED]` | `universal-bundle-parity.golden.json` — `agy`: discovered `vault-helper`, ran `vault-check` (`VAULT_BIN_OK_77`), invoked `probe_bus/probe_ping` (`call_mcp_tool`, `MCP_PING_OK_88`), clean `git status`. `grok`: invoked `probe_bus/probe_ping` (`use_tool`), emitted `run_terminal_command`, denied `web_fetch` (`Fetch: https://example.com` → `cancelled`), clean `git status`. `claude` (`2.1.357`): listed `vault-helper` in `system:init.skills`, connected `probe_bus` HTTP MCP (`tools/list`), clean `git status` (note: dev host's copied `~/.claude/.credentials.json` OAuth token was expired; refresh via `claude /login` before re-running live turn). |

---

## 6. Explicit Non-Goals

To protect simplicity, performance, and agnostic parity, **AgentSDK.NET explicitly will NOT**:

1. **Wrap vendor cloud/remote agent products** (no managed cloud sessions, remote control relays, or vendor-hosted MCP registries). Everything runs on user-controlled hardware.
2. **Enable vendor telemetry, auto-updaters, or feedback uploads** by default. Every driver ships with explicit opt-outs.
3. **Couple core primitives to NATS, any database, or any specific host application.** Local CLIs, web gateways, and distributed workers consume the same pure Ring 0–1 libraries.
4. **Rely on prose system-prompt rules as security boundaries.** Permissions, shell restrictions, protected paths, hop budgets, spending caps, and verification gates are always code-enforced outside the model.
5. **Maintain vendor-specific parity layers for UX-only niceties** (TUIs, proprietary slash-command menus, vendor-only plan UIs, or vendor-only messaging tools).
6. **Build a terminal renderer or PTY scraper.** All execution uses structured protocols (`stream-json` NDJSON and ACP v1 JSON-RPC 2.0).
