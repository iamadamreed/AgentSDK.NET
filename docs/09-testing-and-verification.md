# 09 · Testing, Verification & Pin-Bump Re-Probe Workflow

This document defines the repeatable verification checklist for bumping pinned harness CLI binaries (`claude`, `grok`, `agy`), validating model catalogs, and running offline-safe quality and security tooling (**M12.1**, `#73`).

---

## 1. Harness Pin-Bump Re-Probe Workflow

Historical observations from older CLI releases are **never** carried forward blindly. Whenever a harness binary is upgraded in `Sha256CliPinStore`, complete every step below before merging the pin bump:

- [ ] **Stage outside auto-updater directories:** Install the candidate binary under a read-only, immutable path (for example `/opt/agentsdk/pins/<provider>-<version>/<exe>`), never inside vendor auto-updater folders (`~/.local/share/claude`, `~/.grok/updates`, `~/.agy/updates`, etc.).
- [ ] **Compute lowercase SHA-256 digest:** Record `Sha256CliPinStore.ComputeSha256HexAsync` (or `sha256sum <bin>`) and the exact reported `--version` string in `CliPinEntry`.
- [ ] **Update pinned model catalog:** Reconcile `CliPinEntry.ActiveModels` and `CliPinEntry.DeprecatedModels` against the new CLI release so `CliModelCatalogValidator` rejects unknown or retired model IDs before launching a turn.
- [ ] **Run scratch unauthenticated handshake tests:** Verify environment isolation, zero credential leakage, and clean workspace state across all three providers via `tests/AgentSdk.LiveProbes.Tests/ScratchCliHandshakeTests.cs`:
  ```bash
  dotnet test --project tests/AgentSdk.LiveProbes.Tests/AgentSdk.LiveProbes.Tests.csproj -- --treenode-filter "*ScratchCliHandshakeTests*"
  ```
- [ ] **Run authenticated live probes (`eng/probes/run-milestone0-live-probes.py`):** Re-verify wire framing, fork/resume semantics, and MCP transport in ephemeral isolated temp directories with scrubbed golden fixtures:
  ```bash
  python3 eng/probes/run-milestone0-live-probes.py --probe all
  ```
  Targeted runs accept `--probe p01`, `--probe p03`, `--probe p04`, or `--probe p05`.
- [ ] **Audit CLI flags & retire obsolete workarounds:** Diff `--help` output against current driver flags; prefer stable public flags over private RPCs and remove any workaround no longer reproducible on the newly pinned binary.
- [ ] **Run conformance & golden fixture suite:** Confirm `tests/AgentSdk.Harness.Tests` passes with strict pinning enabled and no unexpected drift in `Fixtures/*.golden.json`.

---

## 2. Offline Toolchain Environment Presets

`OfflineToolchainEnvironment` (`AgentSdk.Hosting.Processes.Execution`) applies cross-platform offline and telemetry opt-out variables without overwriting existing secrets or explicit caller overrides:

| Ecosystem | Environment Variable | Value |
|---|---|---|
| **.NET 10 / 11** | `DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE` | `true` |
| **.NET 10 / 11** | `DOTNET_SDK_VULNERABILITY_CHECK_DISABLE` | `true` |
| **.NET 10 / 11** | `DOTNET_CLI_TELEMETRY_OPTOUT` | `1` |
| **MTP / Testing** | `TESTINGPLATFORM_TELEMETRY_OPTOUT` | `1` |
| **.NET 10 / 11** | `DOTNET_SKIP_FIRST_TIME_EXPERIENCE` | `1` |
| **.NET 10 / 11** | `DOTNET_GENERATE_ASPNET_CERTIFICATE` | `false` |
| **Global Opt-Out** | `DO_NOT_TRACK` | `1` |
| **Node / npm** | `NPM_CONFIG_UPDATE_NOTIFIER` | `false` |
| **Node / npm** | `NPM_CONFIG_AUDIT` | `false` |
| **Node / npm** | `NPM_CONFIG_FUND` | `false` |
| **Node** | `NODE_USE_ENV_PROXY` | `1` |
| **Cargo / Rust** | `CARGO_NET_OFFLINE` | `true` |
| **Go** | `GOPROXY` | `off` |
| **Python / pip** | `PIP_DISABLE_PIP_VERSION_CHECK` | `1` |

---

## 3. Offline Quality & Security Tool Flags

When running static analysis, type checking, or secret/vulnerability scans inside air-gapped or proxy-restricted sandboxes, pass these offline flags:

| Tool | Offline / No-Telemetry Invocation | Purpose |
|---|---|---|
| **pyright** | `pyright` | Local static type checking for probe/helper Python scripts with no outbound telemetry. |
| **Semgrep** | `semgrep scan --metrics off --config <local-rules>` | Static security ruleset scan with metrics and registry phone-home disabled. |
| **TruffleHog** | `trufflehog filesystem . --no-update --no-verification` | Local secret scanning without self-updates or live credential verification calls. |
| **govulncheck** | `govulncheck -db file://<path-to-vuln-db> ./...` | Go vulnerability scanning against a pre-mirrored local database. |
