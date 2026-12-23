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

1. **Zero secrets in `argv` or materialized configs:** Credentials are delivered through restricted `0600` files inside a `0700` `.secrets` directory (or file descriptors where supported) and zeroed/deleted on exit/dispose. External MCP tokens stay strictly inside `McpGateway` memory.
2. **Clean isolated subprocess environments:** `HarnessDriverBase` builds child environments from scratch without inheriting host variables; `HOME`, `XDG_*`, `CLAUDE_CONFIG_DIR`, and `GROK_HOME` are isolated per session.
3. **Fail-closed runtime permissions:** `CompiledToolPermissionPolicy` blocks unknown capabilities, `..` path traversal outside `WorkingDirectory`, `ProtectedPaths` globs, `ReadOnlyWorkspace` mutations, and unquoted shell command chaining (`;`, `&&`, `||`, `|`, backticks, `$(...)`).
4. **Safe host-side Git operations:** `SafeGitWorkspaceCloner` uses `--no-local` clones and always passes `-c core.hooksPath=/dev/null -c core.fsmonitor=false`.
5. **Supply-chain integrity:** All vendored developer skills are commit-pinned and SHA-256 verified via `eng/scripts/verify-skills-lock.py`; release packages carry GitHub build provenance attestations.
