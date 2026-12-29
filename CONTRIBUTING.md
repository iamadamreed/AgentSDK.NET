# Contributing to AgentSDK.NET

Thank you for contributing to **AgentSDK.NET**! Please review these conventions before opening a pull request.

## Architectural Rules

- **Strict concentric rings:** Rings 0 and 1 must **never** reference `NATS.*`, `Google.Protobuf`, `Microsoft.Extensions.AI.*`, database drivers, or sibling concrete harness drivers. Rules are enforced automatically by `tests/AgentSdk.Architecture.Tests`.
- **Multi-targeting:** All libraries target **`net10.0;net11.0`** with `Nullable=enable`, `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, `IsAotCompatible=true`, and `JsonSerializerIsReflectionEnabledByDefault=false`.
- **Public API discipline:** Keep `net10.0` and `net11.0` public surfaces identical and update `PublicAPI.Unshipped.txt` for every public addition or change. Do not add `#pragma warning disable IL*` or `[UnconditionalSuppressMessage]` for trim/AOT warnings.
- **No banned APIs:** Inject `TimeProvider` (never `DateTime.Now`/`Thread.Sleep`), and run subprocesses strictly through `IProcessHost` outside `AgentSdk.Hosting.Processes`.
- **OSS purity:** Never commit secrets, personal names, internal domains, private IP addresses, or absolute developer workstation home paths.

## Design & Architecture Review Before Coding

Before proposing or implementing new public contracts, capabilities, options, or wire fields, follow the 6-step intake rubric and Ring-Placement Decision Tree in [ADR 0003](docs/adr/0003-public-api-design-and-agnostic-parity-guardrails.md):

- Extract the model-agnostic job-to-be-done — never expose raw CLI flags (`Cli*`) or single-vendor settings flat on Ring 0 contracts.
- Apply the **3-Harness Rule**: any new `AgentCapabilities.Supports*` flag must be supported by at least 2 of 3 drivers (Claude, Antigravity, Grok) or carry an explicit ADR exception.
- Keep `AgentSdk.Abstractions` free of `JsonNode`, `JsonElement`, `JsonDocument`, `*RawJson` escape hatches, and transport/protocol terms (`Ndjson`, `StreamJson`, `Acp`, `Nats`, `JetStream`, `Protobuf`, `_meta`).
- Place new code in the outermost owning ring (downstream consumer adapter -> Ring 2 -> concrete harness -> `Hosting.Processes` -> Ring 0 `Abstractions` / Ring 1).
- Never introduce downstream consumer codenames in `src/`, test names, or XML docs.

## Wire, Serialization & Public API Checklist

Whenever you modify Ring 0 contracts (`AgentSessionOptions`, `TurnEvent`, `TurnResult`, `AgentEvent`, etc.), update all four surfaces atomically in the same PR:

1. `PublicAPI.Unshipped.txt` in every affected `src/` project (identical across `net10.0` and `net11.0`).
2. Source-generated `JsonSerializerContext` metadata keeping `Options.Converters.Count == 0` (`CanUseSerializeHandler == true`; place custom converters on properties/types, never context-level).
3. `AgentSdk.Nats` RPC envelopes and mappers (exact bidirectional parity between `AgentSessionOptions` and `NatsSessionCreateRequest`).
4. `src/AgentSdk.Serialization.Protobuf/Protos/agentsdk/session/v1/session.proto`, mappers, and wire-compatibility tests.

Keep `DirectAgentClient` and `NatsAgentClient` strictly symmetric with `IAgentClient` + `IAsyncDisposable`, and do not add unapproved `#pragma warning disable RS00*` suppressions. These invariants are enforced automatically by `tests/AgentSdk.Architecture.Tests/PublicContractGuardrailTests.cs`.

## Local Development Setup

```bash
dotnet tool restore
dotnet build AgentSDK.slnx --configuration Release
dotnet test --solution AgentSDK.slnx --configuration Release --no-build -- --coverage --coverage-output-format cobertura --coverage-settings eng/coverage.settings.xml
dotnet pack AgentSDK.slnx --configuration Release --no-build
./scripts/verify-packages.sh artifacts/package/release
python3 eng/scripts/verify-skills-lock.py
./scripts/verify-oss-hygiene.sh
```

If you use [Lefthook](https://github.com/evilmartians/lefthook), run `lefthook install` to enable pre-commit secret scanning, OSS hygiene, skill lockfile verification, and formatting checks.

## Label Taxonomy & Release Tags

Labels are defined declaratively in [`.github/labels.yml`](.github/labels.yml) and organized across five axes:
1. **Type:** `epic`, `feature`, `bug`, `probe`, `breaking`, `perf`, `security`, `testing`, `ci-cd`, `docs`, `dependencies`
2. **Ring:** `ring-0`, `ring-1`, `ring-2`
3. **Area / Harness:** `harness:claude`, `harness:antigravity`, `harness:grok`, `area:processes`, `area:nats`, `area:worker`, `area:protobuf`, `capabilities`, `mcp`, `behavior-tree`
4. **Priority:** `priority:p0`, `priority:p1`, `priority:p2` (mirrors `WorkPriorityLane`)
5. **Status:** `status:needs-triage`, `status:needs-probe`, `status:ready-for-agent`, `status:in-progress`, `status:blocked`

Releases use **`MinVer`** SemVer tags:
- Pre-release: `v0.1.0-alpha.1`, `v0.1.0-beta.1`, `v0.1.0-rc.1`
- Stable release: `v0.1.0`, `v1.0.0`

**Mandatory release notes:** Before pushing any `v*` tag, add a curated, OSS-pure dated section (`## [X.Y.Z] - YYYY-MM-DD`) with an opening summary paragraph, categorized bullet highlights, and a bottom compare link to [`CHANGELOG.md`](CHANGELOG.md). Preview and validate it with:

```bash
python3 scripts/extract-release-notes.py vX.Y.Z
python3 scripts/extract-release-notes.py --check
```

Pushing a `v*` tag triggers [`.github/workflows/publish.yml`](.github/workflows/publish.yml) to verify, pack all 18 packages (`18 .nupkg` + `18 .snupkg`), extract and validate the release notes from `CHANGELOG.md` (failing closed if missing or incomplete), attest build provenance, publish `.nupkg` artifacts to **GitHub Packages** (`https://nuget.pkg.github.com/iamadamreed/index.json`), and create a GitHub Release with both `.nupkg` and `.snupkg` attached using those curated notes.

## Pull Requests

- Use the provided PR checklist and ensure all CI checks pass (`hygiene-and-format`, `build-test-pack` on `ubuntu-24.04` / `macos-15-intel` / `windows-latest`, and `native-aot-smoke`).
- PRs are automatically labeled by path via [`.github/labeler.yml`](.github/labeler.yml).
- Keep commits focused and free of unrelated formatting churn.
