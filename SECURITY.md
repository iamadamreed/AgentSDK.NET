# Security Policy

## Reporting a Vulnerability

Please **do not** open public GitHub issues for security vulnerabilities, credential leaks, sandbox escapes, or permission-policy bypasses.

Instead, report vulnerabilities privately through **GitHub Security Advisories** (`Security` tab -> `Report a vulnerability`) on [`iamadamreed/AgentSDK.NET`](https://github.com/iamadamreed/AgentSDK.NET/security/advisories).

Include:
- Affected package(s) and version or commit SHA
- Minimal reproduction steps (scrubbed of real credentials and paths)
- Expected security invariant vs observed behavior

## Core Security Boundaries

**AgentSDK.NET** enforces defense-in-depth outside the LLM process:

1. **Zero secrets in `argv` or materialized configs:** Credentials are delivered through restricted `0600` files inside a `0700` `.secrets` directory (moving to owner-only NTFS DACLs on Windows and diskless pipe FD delivery on Unix in M5.1 `#49`) and zeroed/deleted on exit/dispose. External MCP tokens stay strictly inside `McpGateway` memory (failing closed if credentials lack a gateway endpoint in M5.3 `#51`). Shared redaction filters scrub stderr, exceptions, and stage-gate findings.
2. **Clean isolated subprocess environments & resource containment:** `HarnessDriverBase` builds child environments from scratch without inheriting host variables; `HOME`, `XDG_*`, `CLAUDE_CONFIG_DIR`, and `GROK_HOME` are isolated per session. M5 (`#49`, `#50`) adds `cgroups v2` / Win32 Job Objects / macOS `libproc` resource caps, `RLIMIT_CORE=0` / `PR_SET_DUMPABLE=0`, bounded pipe/actor backpressure, 4-tier watchdogs, crash-loop circuit breakers, and host admission control. M6 (`#23`, `#43`, `#44`) adds kernel OS sandboxing (`bwrap` + `seccomp-bpf` + egress proxy/`pasta`, macOS Seatbelt) and crash-surviving detached holders with dead-man lease expiry.
3. **Fail-closed runtime permissions & workspace containment:** `CompiledToolPermissionPolicy` blocks unknown capabilities, `..` path traversal outside `WorkingDirectory`, `ProtectedPaths` globs, `ReadOnlyWorkspace` mutations, and unquoted shell command chaining (`;`, `&&`, `||`, `|`, backticks, `$(...)`). M5.3 (`#51`) adds symlink/reparse canonicalization, macOS APFS case-insensitivity, default `.git/**` / `.claude/**` / `.gemini/**` / `.vscode/**` protection, recursive path-field extraction (`notebook_path`, `cwd`, `old_path`/`new_path`), and hardened shell checks (`bash -c`, path-qualified binaries, `&`, redirects, process substitution).
4. **Safe host-side Git & MCP SSRF defenses:** `SafeGitWorkspaceCloner` uses `--no-local` clones and disables agent-controlled hooks and fsmonitor (`-c core.hooksPath=/dev/null -c core.fsmonitor=false`); M5.3 (`#51`) extends this to `core.symlinks=false`, `safe.bareRepository=explicit`, `protocol.file.allow=never`, `protocol.ext.allow=never`, `diff.external=`, `core.pager=cat`, `credential.helper=`, `GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_GLOBAL=/dev/null`, and `McpGateway` `AllowAutoRedirect = false` + `ConnectCallback` IP validation blocking loopback, RFC1918, link-local/IMDS (`169.254.169.254`, `fd00:ec2::254`), ULA, IPv4-mapped IPv6, and DNS rebinding.
5. **Supply-chain & skill staging integrity:** All vendored developer skills are commit-pinned and SHA-256 verified via `eng/scripts/verify-skills-lock.py`; release packages carry GitHub build provenance attestations. M5.3 (`#51`) enforces `SkillFileEntry.Sha256` / `SizeBytes` verification, `0700` executable permissions, and reserved OS binary shadowing checks in `skill-bin`.
