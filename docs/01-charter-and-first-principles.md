# 01 · Charter & First Principles

This document establishes the design thesis, agnostic-parity target, `.NET 10 / .NET 11` runtime rationale, verified CLI/SDK ground truth, open protocol probes, and explicit non-goals for **AgentSDK.NET**.

---

## 1. Why AgentSDK.NET Exists

Existing agent wrappers sit at two extremes that break down when scaling to a multi-host software factory:

1. **Single-process, single-vendor wrappers:** Tightly coupled to one CLI harness, storing session state and event sequences in memory inside the web/chat process, hitting single-host memory and concurrency ceilings, and relying on prose prompt guardrails under permissive execution modes.
2. **Heavy orchestration platforms:** Force teams to adopt opinionated databases, broker topologies, or proprietary cloud control planes just to run composable coding agents across multiple providers and hosts.

**AgentSDK.NET** provides clean, orthogonal, open-source `.NET 10 / .NET 11` (`net10.0;net11.0`) primitives built from first principles:
- **NATS is an optional feature library** — never baked into core session, capability, MCP, gate, or statechart logic.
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
fragile headless execution.        statecharts & queues in SDK + HTTP MCP.   High churn; locked to one vendor.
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
| **Type & Statechart Ergonomics** | Strong OOP + pure functional modeling; **C# 15 / `.NET 11`** (GA Nov 2026) adds native `union` types and `closed` hierarchies for exhaustive statechart/event matching. | Multi-target `net10.0;net11.0` so `.NET 10` hosts consume packages today. |
| **Inner Build/Test Loop** | Fast JIT + `Microsoft.Testing.Platform` (MTP) embedded test runner removes VSTest overhead. | Run `PublishAot=true` only in Linux CI release pipelines — never inside fast agent verify loops or cross-OS from macOS (cross-OS NativeAOT is not supported). |
| **OS Process & Sandbox Control** | `ProcessStartInfo` lacks `fork()`/`pre_exec` and native Linux `unshare`/`setns`. | Isolate Linux sandboxing behind `IProcessHost` by delegating to standard `bwrap` + `pasta` (or an optional standalone native helper binary). |
| **Polyglot Interoperability** | Teams running Go, Rust, Swift, or TypeScript services cannot link C# assemblies in-process. | Optional `AgentSdk.Serialization.Protobuf` exposes versioned Protobuf v3 wire contracts over NATS. |

---

## 4. Verified Ground Truth (`[CONFIRMED]`, 2026-12-22)

All entries below were verified against public specifications, official repositories, and scratch-isolated local CLI probes (`HOME`, `GROK_HOME`, `ANTIGRAVITY_HOME`):

| Component | Version / Source | Status | Verified Capabilities & Facts |
|---|---|---|---|
| **.NET Toolchains & Core SDKs** | `.NET SDK 10.0.x` & `11.0.x` (C# 14/15 GA), `NATS.Net 2.7+`, `ModelContextProtocol` C# SDK `v2.5+` | `[CONFIRMED]` | `MCP 2026-07-28` standardized remote MCP on **stateless Streamable HTTP** (`Stateless = true`) and `SEP-2640` (`io.modelcontextprotocol/skills`). Official Tier-1 MCP SDKs exist for TypeScript, C#, and Go; `csharp-sdk` is NativeAOT/trim-safe. |
| **ACP SDK Ecosystem** | Agent Client Protocol v1 stable + v2 preview RFDs | `[CONFIRMED]` | Official Tier-1 ACP SDKs exist for TypeScript and Rust; Go and C# rely on community packages or lean JSON-RPC 2.0 over stdio (`System.Text.Json` source-gen / `StreamJsonRpc`). Keeping our ACP surface to 6 core verbs avoids third-party SDK churn. |
| **Agent Skills Standard** | `agentskills.io` (`SKILL.md` YAML + Markdown) | `[CONFIRMED]` | Widely adopted (`name <= 64`, `description <= 1024`, `compatibility <= 500`), but zero-edit portability breaks on discovery directories (`.agents/skills/` vs `.claude/skills/` vs `.gemini/skills/` vs `.grok/skills/`) and vendor frontmatter (`allowed-tools`, `context: fork`, `!`cmd``). |
| **Claude Code (`claude`)** | `2.1.356` (CLI help + live inspection) | `[CONFIRMED]` | Bidirectional NDJSON (`-p --input-format stream-json --output-format stream-json --verbose --include-partial-messages`), `--session-id <uuid>`, `--resume <id>`, `--fork-session`, `--model`, `--effort`, `--json-schema`, `--mcp-config --strict-mcp-config`, `--allowedTools`/`--disallowedTools`, `--permission-prompt-tool stdio`, FD credentials (`CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR`), and opt-outs (`CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`, `DISABLE_TELEMETRY=1`, `DISABLE_AUTOUPDATER=1`, `ENABLE_CLAUDEAI_MCP_SERVERS=false`). **Key operational facts:** (1) headless `claude -p` does **not** load MCP-served skills (local disk materialization is mandatory); (2) `--plugin-dir` mods in `2.1.292+` can override `--settings` `PreToolUse` hooks and `permissions.deny` unless `--managed-settings` is set (stage pure skills under isolated `$CLAUDE_CONFIG_DIR/skills/`); (3) main subscription sessions use a **`1h` prompt-cache TTL**, while **forks and subagents use only `5m`**; (4) background Bash can leave premature `idle` signals (`CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1` prevents this); (5) resolve the underlying CLI `realpath` against host `HOME` prior to overriding `HOME=<sessionHomeDir>` so wrapper shims referencing `$HOME/.local/bin/*` do not fail with `exit 126`. |
| **Antigravity (`agy`)** | `1.6.2` (**live-probed** `agy acp --stdio --disable-telemetry` + builtin customization docs) | `[CONFIRMED]` | Speaks **ACP v1** (`protocolVersion: 1`, `Antigravity ACP Server 1.6.2`). Advertises `loadSession: true`, `sessionCapabilities: {resume, close, load, list, additionalDirectories, fork}` (**`fork` is ACP-only, not in `agy --print`**), `promptCapabilities: {image, audio, embeddedContext}`, `mcpCapabilities: {http: true}` (**no legacy `sse`**), `authMethods: [oauth-personal, gemini-api-key, agent-platform]`. Discovers `skills/<name>/SKILL.md`, `plugins/<name>/plugin.json`, and `skills.json`/`plugins.json` under `~/.gemini/config/` (`24 KB`/file & `20,000`-token rules budget). Built-in tools: `read_file`, `edit_file`, `write_file`, `grep_search`, `find_by_name`, `run_command`, `search_web`. **Isolation fact:** `--gemini-dir` (default `.gemini`) and `--app-data-dir` (default `antigravity-cli`) are **relative to `HOME`** (passing absolute paths nests them under `HOME`); setting `HOME=<sessionHomeDir>` with default flags keeps 100% of Antigravity state inside `<sessionHomeDir>`. |
| **Grok Build (`grok`)** | `1.0.116` (**live-probed** `grok agent stdio` + `grok inspect --json`) | `[CONFIRMED]` | Speaks **ACP v1** (`protocolVersion: 1`). Advertises `loadSession: true`, `sessionCapabilities: {list, resume, close}` + `_x.ai/session/fork` (and CLI `--fork`), `promptCapabilities: {image, embeddedContext}`, `mcpCapabilities: {http, sse}`, `modelState` (`grok-4.6` 500k ctx with `low\|medium\|high\|xhigh` effort; `grok-4.5`), `cancelRewind: true`. Discovers `.agents/skills/<name>/SKILL.md`, `.grok/agents/<name>.md`, `--plugin-dir`, `--agents <json>`, `--agent <name>`. **Host-leak warning:** `externalCompat` enables `claude` and `cursor` user skills/rules/agents/mcps/hooks by default — isolate both `HOME` and `GROK_HOME`. |

---

## 5. Open Protocol Probes (`[NEEDS-PROBE]` — Milestone 0 Gate)

Unverified items that must be proven via scratch-isolated probes before production driver code is finalized. Scrubbed golden JSON/JSON-RPC captures live under `tests/AgentSdk.Harness.Tests/Fixtures/`.

| Probe ID | Harness | Question to Prove | Pass Criteria |
|---|---|---|---|
| **`P-01`** | `agy acp` | Exact JSON-RPC wire payloads for `session/new`, `session/prompt`, `session/update`, `session/fork`, `session/cancel`, `session/request_permission`, and `_meta.antigravity.turnUsage` (including cache-read/write counts and `systemPrompt.append`). | Captured golden frames for every method; exact field names and types verified against `Antigravity ACP Server 1.6.2`. |
| **`P-02`** | `agy` | Complete filesystem isolation & unattended auth: unauthenticated scratch isolation (`HOME=<sessionHomeDir>` with default `HOME`-relative `--gemini-dir` / `--app-data-dir`) and `-32000` handshake golden capture are verified via `eng/probes/run-milestone0-probes.py`. Remaining check: non-interactive credential injection for `gemini-api-key` and `agent-platform`. | Clean scratch dir run produces zero touches outside scratch path and authenticates headlessly without interactive browser login. |
| **`P-03`** | `grok agent stdio` | Unattended auth & config isolation in a fresh `GROK_HOME`: unauthenticated scratch isolation (`HOME=<sessionHomeDir>` + `GROK_HOME=<sessionGrokHome>`) and `-32000` handshake golden capture are verified via `eng/probes/run-milestone0-probes.py`. Remaining check: unattended auth with `XAI_API_KEY` or `auth_provider_command` and zero outbound phone-home on startup/close. | Clean scratch `GROK_HOME` completes ACP `initialize` -> `session/new` without touching host home configs or triggering remote session-search calls. |
| **`P-04`** | `agy` | On-disk session checkpoint layout for cross-host migration and restore (already known for Claude: `<config>/projects/<encoded-cwd>/<sid>.jsonl` + sidecars; Grok: `$GROK_HOME/sessions/<encoded-cwd>/<id>/`). | Minimal file set identified, copied to a second scratch dir at the same canonical cwd path, and resumed via `session/resume` / `session/load`. |
| **`P-05`** | `claude`, `agy acp`, `grok agent stdio` | End-to-end universal capability bundle parity: materialize one canonical `dotnet-expert` agent + `bitwarden`-shaped skill (`SKILL.md` + `bin/` wrapper + `references/`) + loopback HTTP MCP server into `<sessionConfigDir>` and verify discovery, `skill-bin` `PATH` execution, runtime tool-permission enforcement (including Antigravity web-fetch tool name), and clean `git status`. | All 3 harnesses discover the skill via progressive disclosure, execute the symlinked `bin/` wrapper, enforce the same `ToolCapability` allow/deny rules, reach the HTTP MCP server, and leave target `git status` empty. |

---

## 6. Explicit Non-Goals

To protect simplicity, performance, and agnostic parity, **AgentSDK.NET explicitly will NOT**:

1. **Wrap vendor cloud/remote agent products** (no managed cloud sessions, remote control relays, or vendor-hosted MCP registries). Everything runs on user-controlled hardware.
2. **Enable vendor telemetry, auto-updaters, or feedback uploads** by default. Every driver ships with explicit opt-outs.
3. **Couple core primitives to NATS, any database, or any specific host application.** Local CLIs, web gateways, and distributed workers consume the same pure Ring 0–1 libraries.
4. **Rely on prose system-prompt rules as security boundaries.** Permissions, shell restrictions, protected paths, hop budgets, spending caps, and verification gates are always code-enforced outside the model.
5. **Maintain vendor-specific parity layers for UX-only niceties** (TUIs, proprietary slash-command menus, vendor-only plan UIs, or vendor-only messaging tools).
6. **Build a terminal renderer or PTY scraper.** All execution uses structured protocols (`stream-json` NDJSON and ACP v1 JSON-RPC 2.0).
