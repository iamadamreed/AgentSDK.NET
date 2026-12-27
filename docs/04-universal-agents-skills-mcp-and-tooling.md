# 04 · Universal Agents, Skills, MCP & Tooling Parity

This document specifies **`AgentSdk.Capabilities`** (Ring 1, zero NATS) — the canonical package that guarantees **Agents** (`dotnet-expert`, `pr-reviewer`, `security-auditor`), **Skills** (`bitwarden`, `agentskills.io` catalogs), **MCP servers** (`db-inspector`, `github`, custom bridges), and **Tooling** (`FileRead`, `ShellExec`, host CLI toolchains) are **authored once and execute identically across Claude Code, Antigravity (`agy`), and Grok Build (`grok`)**.

---

## 1. Design Mandate — Author Once, Run on Any Model or Host

Organizations should never fork `dotnet-expert.md`, `pr-reviewer.md`, or `bitwarden/SKILL.md` three times for three different vendor CLIs, and running an agent on a repository must **never** leave generated config files dirtying the target git working tree.

```mermaid
flowchart LR
    subgraph Canonical["Canonical Assets (Author Once)"]
        Agents["AgentPackage\n(dotnet-expert · pr-reviewer)"]
        Skills["SkillPackage\n(bitwarden · agentskills.io)"]
        Mcps["CanonicalMcpServer\n(db-inspector · github · stdio/http/sse)"]
        Tools["ToolCapability + ToolchainSpec\n(FileRead · ShellExec · dotnet>=10)"]
    end

    subgraph Compiler["AgentSdk.Capabilities (Ring 1, Zero NATS)"]
        CapComp["CapabilityCompiler\n(Validate · Resolve · Sort Schemas)"]
        Mat["IBundleMaterializer\n(Isolated <sessionConfigDir>)"]
        Gw["McpGateway\n(Auth Injection · SSE->HTTP · Filters)"]
    end

    subgraph Targets["Harness Targets (Zero Repo Pollution)"]
        Claude["Claude Code\nCLAUDE_CONFIG_DIR/skills · --agents\n--mcp-config · can_use_tool"]
        Agy["Antigravity (agy acp)\nconfig/skills.json · plugins.json\nmcp_config.json · session/request_permission"]
        Grok["Grok Build (grok agent stdio)\n--plugin-dir · --agents · GROK_HOME\nsession/request_permission"]
    end

    Agents & Skills & Mcps & Tools --> CapComp
    CapComp --> Mat & Gw
    Mat & Gw --> Claude & Agy & Grok
```

### Hard Invariants
1. **Zero target-repo pollution:** Every materialized skill, plugin manifest, agent definition, MCP config, and symlinked `skill-bin/` directory lives inside `<sessionConfigDir>`. `git status` in the target repository stays 100% clean.
2. **Progressive disclosure everywhere:** Skills inject only `(name, description)` into initial context; full `SKILL.md` bodies and `references/` are loaded on demand across all three harnesses.
3. **Deterministic byte-identical ordering:** Agents, skills, MCP servers, and tool schemas are emitted in sorted lexicographic order so `Resume` and `Fork` preserve vendor prompt caches.
4. **No plaintext secrets in materialized configs:** External MCP tokens and API keys stay inside `ICredentialResolver` / `McpGateway` memory or FD/`0600` credential bindings.

---

## 2. Pillar 1 — Universal Skills (`SkillPackage` & `SkillMaterializer`)

### 2.1 Why Local Disk Materialization Is Mandatory

`[CONFIRMED]`: **`claude -p` (headless / SDK mode) does not load MCP-served skills**, and background subagents cannot read MCP skill resources (`SEP-2640`). To guarantee 100% skill parity across interactive sessions, headless workers, and subagents on **Claude, Antigravity, and Grok**, `SkillMaterializer` always stages skill bundles onto local disk inside `<sessionConfigDir>/skills/<name>/` (fetching SHA-256 content-addressed archives from `IArtifactStore` when running on remote workers).

> **Claude Code safety rule:** Stage pure skills under isolated `$CLAUDE_CONFIG_DIR/skills/<name>/SKILL.md` rather than `--plugin-dir`. In Claude Code `2.1.292+`, plugin mods loaded via `--plugin-dir` can override `--settings` `PreToolUse` hooks and `permissions.deny` rules unless restrictive `--managed-settings` is also enforced.

### 2.2 Canonical Skill Layout & Record

```text
<skill-name>/
├── SKILL.md            # YAML frontmatter (name, description, optional grants/probes) + Markdown body
├── bin/                # Executable wrappers (chmod 0755, symlinked into <sessionConfigDir>/skill-bin)
├── scripts/            # Helper scripts (chmod 0755)
├── references/         # Bulk manuals & API docs loaded on demand
├── examples/           # Reference implementations
└── assets/             # Templates & static data
```

```csharp
namespace AgentSdk.Capabilities.Skills;

public sealed record SkillPackage
{
    public required string Name { get; init; }              // lowercase hyphenated, e.g. "bitwarden"
    public required string Version { get; init; }           // SemVer or content SHA-256
    public required string Description { get; init; }       // Progressive-disclosure trigger text
    public required string BodyMarkdown { get; init; }      // Normalized (no vendor !`cmd` expansion)
    public IReadOnlyList<ToolCapabilityGrant> RequiredToolGrants { get; init; } = [];
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];
    public IReadOnlyList<string> RequiredHostCapabilities { get; init; } = [];
    public IReadOnlyList<SkillStatusProbe> StatusProbes { get; init; } = [];
    public IReadOnlyList<SkillFileEntry> Files { get; init; } = []; // bin/, scripts/, references/, assets/
    public string? BundleSha256 { get; init; }
}

public sealed record SkillStatusProbe(string Name, string Executable, IReadOnlyList<string> Args);

public sealed record SkillFileEntry(
    string RelativePath,
    bool IsExecutable,
    string Sha256,
    long SizeBytes);
```

### 2.3 Worked Case Study — Making a `bitwarden` CLI Skill Universal

A real-world local secret-manager skill wrapping `bw serve` over a user-only unix socket (`~/.bw-daemon/bw.sock`) illustrates **four concrete portability traps** that `SkillMaterializer` solves automatically so the skill works identically on Claude, Antigravity, and Grok:

| # | Real `bitwarden` Skill Pattern | Why It Breaks Cross-Provider | Universal SDK Solution |
|---|---|---|---|
| **1** | Hardcoded `.claude/skills/bitwarden/bin/bw-run` paths in prose & `allowed-tools` | Other CLIs and isolated worker dirs don't have `.claude/skills/...` inside the cwd | `SkillMaterializer` stages the skill into `<sessionConfigDir>/skills/bitwarden/`, sets `0755` on `bin/*`, symlinks granted executables (`bw-unlock`, `bw-daemon`, `bw-run`, `bw-get`) into `<sessionConfigDir>/skill-bin` at the **front of `PATH`**, exports `AGENTSDK_SKILLS_DIR`, and rewrites `.claude/skills/<name>/` prefixes on import. |
| **2** | Claude-only frontmatter `allowed-tools: ["Bash(.claude/skills/bitwarden/bin/bw-run:*)", "Bash(curl --silent --unix-socket ~/.bw-daemon/*)"]` | Silently ignored by Antigravity and Grok (or causes repeated manual permission prompts) | `ClaudeMarkdownImporter` parses frontmatter grants into canonical `ToolCapabilityGrant[]`, which compile into launch allowlists **and** the runtime `IPermissionPolicy` enforced across all 3 harnesses. |
| **3** | Claude-only inline preprocessor `` !`.claude/skills/bitwarden/bin/bw-daemon status ...` `` | Literal syntax leaks into Antigravity/Grok prompts, and dynamic stdout busts prompt caches on `Resume`/`Fork` | Normalized on import into declarative `StatusProbes` (executed once on worker demand or documented as explicit instruction: *"Check daemon status by running `bw-daemon status`"*). Keeps `SKILL.md` byte-identical and cache-safe. |
| **4** | Depends on local binaries (`bw>=2026.3.0`, `jq`, `curl`) and `~/.bw-daemon/bw.sock` | A distributed Linux worker without `bw` or an unlocked daemon socket would fail mid-turn | `SkillPackage` declares `RequiredToolchains: ["bw>=2026.3.0", "jq", "curl"]` and `RequiredHostCapabilities: ["bw-daemon-socket"]`. WorkQueue placement routes vault tasks only to hosts advertising those probed capabilities. |

---

## 3. Pillar 2 — Universal Agents (`AgentPackage` — `dotnet-expert` & `pr-reviewer`)

An `AgentPackage` replaces vendor-specific `.claude/agents/*.md`, `.grok/agents/*.md`, and database-coupled bot configurations with one strongly typed, serializable definition.

```csharp
namespace AgentSdk.Capabilities.Agents;

public enum ModelTier
{
    FrontierReasoning = 1, // Architecture, security audit, complex debugging
    BalancedCoding = 2,    // Feature implementation, refactoring, PR review
    FastScout = 3,         // Triage, codebase lookup, lightweight checks
}

public sealed record ModelIntent(
    ModelTier Tier,
    AgentProviderId? PreferredProvider = null,
    IReadOnlyDictionary<AgentProviderId, string>? ProviderModelOverrides = null,
    IReadOnlyList<AgentProviderId>? FallbackOrder = null,
    ReasoningEffort? Effort = null);

public sealed record AgentPackage
{
    public required string Slug { get; init; }          // e.g. "dotnet-expert", "pr-reviewer"
    public required string Version { get; init; }       // SemVer or content hash
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required string SystemPrompt { get; init; }  // Frozen verbatim at session start (cache invariant)
    public required ModelIntent Model { get; init; }
    public IReadOnlyList<string> Skills { get; init; } = [];
    public IReadOnlyList<string> McpServers { get; init; } = [];
    public IReadOnlyDictionary<string, McpToolFilter> McpToolFilters { get; init; }
        = new Dictionary<string, McpToolFilter>();
    public IReadOnlyList<string> SdkToolPacks { get; init; } = ["artifacts", "human_gates"];
    public required ToolPolicySpec Tools { get; init; }
    public SubagentPolicySpec Subagents { get; init; } = new();
    public BudgetSpec Budgets { get; init; } = new();
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];
    public IReadOnlyList<string> PlacementTags { get; init; } = [];
    public string? OutputJsonSchema { get; init; }
}
```

### 3.1 Concrete Examples

**`dotnet-expert` (Builder / Implementer — runs on Claude, Antigravity, or Grok):**
```csharp
var dotnetExpert = new AgentPackage
{
    Slug = "dotnet-expert",
    Version = "1.0.0",
    DisplayName = ".NET Platform Expert",
    Description = "Implements, debugs, and verifies .NET 10/11 services following Clean Architecture and AOT-safe patterns.",
    SystemPrompt = "You are a senior .NET 10/11 engineer. Make minimal, verified changes...",
    Model = new ModelIntent(
        Tier: ModelTier.BalancedCoding,
        Effort: ReasoningEffort.High,
        FallbackOrder: [AgentProviderId.Claude, AgentProviderId.Grok, AgentProviderId.Antigravity]),
    Skills = ["bitwarden", "otel-diagnostics", "distributed-events"],
    McpServers = ["db-inspector"],
    SdkToolPacks = ["artifacts", "human_gates", "collaboration", "behavior_tree"],
    Tools = new ToolPolicySpec
    {
        Allowed = [
            ToolCapability.FileRead,
            ToolCapability.FileSearch,
            ToolCapability.FileWrite,
            ToolCapability.ShellExec,
        ],
        AllowedShellPrefixes = ["dotnet", "git", "rg", "jq", "bw-run", "bw-daemon"],
        DeniedShellPatterns = [@"git\s+push\s+--force", @"git\s+reset\s+--hard", @"rm\s+-rf\s+/"],
        ProtectedPaths = [".github/workflows/**", "Directory.Packages.props"],
    },
    RequiredToolchains = [new("dotnet", ">=10.0.0"), new("git")],
    PlacementTags = ["os:linux", "dotnet:10"],
};
```

**`pr-reviewer` (Read-Only Cross-Model Reviewer):**
```csharp
var prReviewer = new AgentPackage
{
    Slug = "pr-reviewer",
    Version = "1.0.0",
    DisplayName = "PR Reviewer",
    Description = "Read-only adversarial reviewer producing structured ReviewVerdict findings.",
    SystemPrompt = "Review the candidate diff against PLAN.md and repository conventions. Never edit files.",
    Model = new ModelIntent(Tier: ModelTier.FrontierReasoning, Effort: ReasoningEffort.High),
    Skills = ["working-pull-requests"],
    McpServers = ["github", "db-inspector"],
    McpToolFilters = new Dictionary<string, McpToolFilter>
    {
        ["github"] = new(AllowedTools: ["pull_request_read", "list_pull_requests", "create_review_comment"]),
        ["db-inspector"] = new(AllowedTools: ["describe_table", "query_logs"]),
    },
    SdkToolPacks = ["artifacts", "behavior_tree"],
    Tools = new ToolPolicySpec
    {
        Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch, ToolCapability.ShellExec],
        AllowedShellPrefixes = ["git diff", "git log", "git show", "dotnet build --no-restore"],
        ReadOnlyWorkspace = true,
    },
    OutputJsonSchema = ReviewVerdictSchema.Json,
    RequiredToolchains = [new("git"), new("dotnet", ">=10.0.0")],
};
```

### 3.2 Dual Execution Parity & Legacy Importers
- **One definition, two roles:** Every `AgentPackage` runs identically as:
  1. A **primary session agent** (`client.CreateSessionAsync(new() { Agent = "dotnet-expert", Provider = AgentProviderId.Grok })` — switch `Provider` to `Claude` or `Antigravity` in one field).
  2. A **delegated subagent** (compiled into native `--agents` / `.grok/agents` for permitted local scouts, AND exposed through the Worker MCP `spawn_subagent` catalog for cross-model, cross-host delegation).
- **Zero-friction importers & loaders:**
  - `ClaudeMarkdownImporter` — parses existing `.claude/agents/*.md` and `.claude/skills/*/SKILL.md` (mapping `tools: Read, Grep, Glob, Bash` and frontmatter `allowed-tools`, rewriting `.claude/skills/...` paths, normalizing `!`cmd``).
  - `AgentSkillsDirectoryLoader` — walks standard `agentskills.io` skill repositories (`<category>/<name>/SKILL.md` or `<name>/SKILL.md`, excluding `evals/` and dotfiles), with optional `SEP-2640` MCP Skills catalog sync.
  - `ManifestPackageLoader` — loads declarative JSON/YAML `AgentPackage` manifests from local folders, Git repositories, or an application database adapter.

---

## 4. Pillar 3 — Universal MCP (`CanonicalMcpServer` & `McpGateway`)

```csharp
namespace AgentSdk.Capabilities.Mcp;

public sealed record CredentialRef(string Key, string TargetHeaderOrEnv);

public sealed record McpToolFilter(
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DeniedTools = null);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "transport")]
[JsonDerivedType(typeof(StdioMcpServer), "stdio")]
[JsonDerivedType(typeof(StreamableHttpMcpServer), "http")]
[JsonDerivedType(typeof(LegacySseMcpServer), "sse")]
public abstract record CanonicalMcpServer
{
    public required string Name { get; init; }
    public IReadOnlyList<CredentialRef> Credentials { get; init; } = [];
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];
}

public sealed record StdioMcpServer : CanonicalMcpServer
{
    public required string Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
}

public sealed record StreamableHttpMcpServer : CanonicalMcpServer
{
    public required Uri Endpoint { get; init; }
    public IReadOnlyDictionary<string, string> StaticHeaders { get; init; } = new Dictionary<string, string>();
}

public sealed record LegacySseMcpServer : CanonicalMcpServer
{
    public required Uri SseEndpoint { get; init; }
    public IReadOnlyDictionary<string, string> StaticHeaders { get; init; } = new Dictionary<string, string>();
}
```

### Automatic `McpGateway` Proxy (Solves Transport Gaps & Secret Leakage)
Instead of pointing agent CLIs straight at remote MCP endpoints with plaintext tokens on disk, workers route external HTTP/SSE servers through the embedded loopback **`McpGateway`** (`http://127.0.0.1:<port>/mcp-gateway/<sessionToken>/<serverName>`):
1. **Bridges legacy SSE → Streamable HTTP:** Antigravity rejects legacy `sse` MCP servers (`[CONFIRMED]` in builtin `agy-customizations/docs/mcp_servers.md`); `McpGateway` terminates legacy SSE upstream and exposes standard Streamable HTTP downstream so every harness works seamlessly.
2. **Zero secrets inside CLI configs or subprocess envs:** Upstream `Authorization` headers are resolved from `ICredentialResolver` and injected inside the gateway proxy only.
3. **Per-agent tool filtering + cache-safe sorting:** Filters `tools/list` and enforces `tools/call` against `McpToolFilter` (e.g., read-only GitHub tools for `pr-reviewer`), returning tool definitions in deterministic sorted order.

### Per-Provider Bundle Compilation Matrix

| Canonical Asset | Claude Code (`Harness.Claude`) | Antigravity (`Harness.Antigravity`) | Grok Build (`Harness.Grok`) |
|---|---|---|---|
| **Skill Bundle** | `<sessionConfigDir>/claude/skills/<name>/SKILL.md` (isolated `CLAUDE_CONFIG_DIR` — avoids `--plugin-dir` permission override in `2.1.292+`) | `<sessionConfigDir>/gemini/config/skills.json` pointing to staged `skills/` (isolated `--gemini-dir`) | `<sessionConfigDir>/plugin/skills/<name>/SKILL.md` loaded via `--plugin-dir` *(between `agent` and `stdio`)* |
| **Agent Definition** | `--agents <file.json>` (or `--system-prompt` for primary session) | Primary: `_meta.antigravity.systemPrompt.append` `[CONFIRMED]` (`model`/`thought_level` via `session/set_config_option` tracked in **M4.1 / `#39`**); Subagents: Fabric MCP `spawn_subagent` | `--agents <json>` / `<sessionConfigDir>/grok/agents/<slug>.md` (isolated `GROK_HOME`) |
| **MCP Servers** | `--mcp-config <file.json> --strict-mcp-config` (points to Worker MCP + `McpGateway`) | Isolated `mcp_config.json` / ACP `session/new.mcpServers` (Streamable `http` → Worker MCP + `McpGateway`) | Isolated `GROK_HOME` config / ACP `session/new.mcpServers` (`http` → Worker MCP + `McpGateway`) |
| **Host Hook Isolation** | `CLAUDE_CONFIG_DIR` isolated; no host `~/.claude` leakage | `HOME`-relative isolation via `--gemini-dir` + `--app-data-dir` `[CONFIRMED]` | Isolated `HOME` + `GROK_HOME` (`hostHomeLeakedInInspect: false`, `decoyClaudeReferenced: false` `[CONFIRMED]`) |

> **Verified M0 Skill & MCP Parity (`P-05`, 2026-12-23):**
> - **`claude 2.1.357`:** Listed `vault-helper` in `system:init.skills`, connected HTTP MCP `probe_bus` (`tools/list`), and kept `git status` clean. *(Run `claude /login` before live turns if `~/.claude/.credentials.json` is expired.)*
> - **`agy 1.6.3`:** Discovered `vault-helper`, ran `vault-check` (`run_command`, `VAULT_BIN_OK_77`), invoked `probe_bus/probe_ping` (`call_mcp_tool`, `MCP_PING_OK_88`), and kept `git status` clean.
> - **`grok 1.0.116`:** Invoked `probe_bus/probe_ping` (`use_tool` with `rawInput.tool_name`), denied `web_fetch` (`Fetch: https://example.com` → `cancelled`), and kept `git status` clean.
>
> **OSS library adoption (M8, `#36`–`#37` — Implemented & Tested):** `ClaudeMarkdownImporter` parses YAML frontmatter via `VYaml 1.6.2` (`YamlParser.FromBytes`, zero reflection, NativeAOT-safe, preserving quoted commas inside scalar strings), `SkillMaterializer` and `BundleMaterializer` share `YamlScalarFormatter`, `SemVerRangeMatcher` delegates to `Semver 3.0.0` (`SemVersionRange.TryParseNpm`), and unified `PathGlobMatcher` delegates to `Microsoft.Extensions.FileSystemGlobbing 11.0.1` (`Matcher`) with a bounded non-backtracking fallback for `?` globs. `ModelContextProtocol.Extensions.Skills` was removed after confirming its `SkillFrontmatter` / `SkillValidation` helpers are internal and would pull `ModelContextProtocol.Core` into Ring 1.

---

## 5. Pillar 4 — Universal Tooling & Host Toolchains

### 5.1 Canonical `ToolCapability` Taxonomy & Provider Mapping

```csharp
namespace AgentSdk.Capabilities.Tools;

public enum ToolCapability
{
    FileRead = 1,
    FileSearch = 2,
    FileWrite = 3,
    ShellExec = 4,
    WebFetch = 5,
    WebSearch = 6,
    McpAccess = 7,
}
```

| Canonical Capability | Claude Code Tools | Antigravity (`agy`) Tools | Grok Build (`grok`) Tools |
|---|---|---|---|
| `FileRead` | `Read` | `read_file` | Read tools (`--tools`) |
| `FileSearch` | `Grep`, `Glob` | `grep_search`, `find_by_name` | Search/list tools (`--tools`) |
| `FileWrite` | `Edit`, `Write`, `NotebookEdit` | `edit_file`, `write_file` | Edit/write tools (`--tools`) |
| `ShellExec` | `Bash` | `run_command` `[CONFIRMED]` | `run_terminal_command` `[CONFIRMED]` |
| `WebFetch` | `WebFetch` | URL fetch tool *(canonical `name` emitted separately from display `title` `[CONFIRMED]`)* | `web_fetch` (`--disable-web-search` before `agent` when off) `[CONFIRMED]` |
| `WebSearch` | `WebSearch` | `search_web` | Web search (`--disable-web-search` before `agent` when off) |
| `McpAccess` | `mcp__<server>__*` | `call_mcp_tool` *(filtered via `McpGateway`)* `[CONFIRMED]` | `use_tool` with `rawInput.tool_name` *(filtered via `McpGateway`)* `[CONFIRMED]` |

### 5.2 Double Enforcement Invariant
1. **Launch-time pruning:** `IToolPolicyCompiler` emits each provider's native allow/deny CLI flags (`--tools` / `--disallowedTools` / `--allow` / `--deny`), saving tool-schema tokens and removing forbidden tools from the model's prompt entirely.
2. **Runtime permission callback:** Every runtime approval callback (`can_use_tool` on Claude, ACP `session/request_permission` on Antigravity & Grok) routes into the **exact same C# `IPermissionPolicy` chain** inside `SessionRuntime` — enforcing `AllowedShellPrefixes`, `DeniedShellPatterns`, `ProtectedPaths`, and `ReadOnlyWorkspace` consistently across every provider. Antigravity emits canonical `tool_call` `name` separately from display `title`, while Grok supplies the real tool name in `_meta["x.ai/tool"].name` (with `rawInput.tool_name` for `use_tool` MCP calls) `[CONFIRMED]`.

### 5.3 Host Toolchain Discovery (`ToolchainSpec` & `WorkerToolchainProbe`)

```csharp
public sealed record ToolchainSpec(string Name, string? VersionRange = null);
public sealed record InstalledToolchain(string Name, string Version, string ResolvedPath);
```

On startup (and periodically on upgrade), every worker runs `WorkerToolchainProbe` against its configured toolchain allowlist (e.g., `dotnet`, `git`, `gh`, `bw`, `jq`, `curl`, `python3`, `rg`, `xcodebuild`) and publishes `InstalledToolchain[]` + `HostCapabilities[]` (such as `"bw-daemon-socket"`) into `<P>_WORKERS` KV. Placement never dispatches an `AgentPackage` or `SkillPackage` to a host missing a required binary or minimum version.

### 5.4 Cache-Safe Status Probes & Tail Context Injection *(M12.4, `#76`)*

- **`SkillStatusProbeRunner` (`AgentSdk.Capabilities.Skills`):** Executes declarative `SkillStatusProbe` argv arrays directly (no shell interpolation), enforces strict per-probe `TimeProvider`-backed timeouts and output character caps (`DefaultMaxOutputChars = 1024`), validates arguments against NUL bytes, sorts results deterministically (`StringComparer.Ordinal`), and scrubs output via `SecretRedactor`.
- **`TailContextInjector` (`AgentSdk.Capabilities.Prompts`):** Appends matched lesson snippets and sorted probe results strictly onto the per-turn tail (`<= 1,500`-token budget cap, deterministic truncation) while preserving the frozen `SystemPromptSnapshot` byte-identically so `Resume` and `Fork` never invalidate vendor prompt caches.
