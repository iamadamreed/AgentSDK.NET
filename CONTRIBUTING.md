# Contributing to AgentSDK.NET

Thank you for contributing to **AgentSDK.NET**! Please review these conventions before opening a pull request.

## Architectural Rules

- **Strict concentric rings:** Rings 0 and 1 must **never** reference `NATS.*`, `Google.Protobuf`, `Microsoft.Extensions.AI.*`, database drivers, or sibling concrete harness drivers. Rules are enforced automatically by `tests/AgentSdk.Architecture.Tests`.
- **Multi-targeting:** All libraries target **`net10.0;net11.0`** with `Nullable=enable`, `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, `IsAotCompatible=true`, and `JsonSerializerIsReflectionEnabledByDefault=false`.
- **Public API discipline:** Keep `net10.0` and `net11.0` public surfaces identical and update `PublicAPI.Unshipped.txt` for every public addition or change. Do not add `#pragma warning disable IL*` or `[UnconditionalSuppressMessage]` for trim/AOT warnings.
- **No banned APIs:** Inject `TimeProvider` (never `DateTime.Now`/`Thread.Sleep`), and run subprocesses strictly through `IProcessHost` outside `AgentSdk.Hosting.Processes`.
- **OSS purity:** Never commit secrets, personal names, internal domains, private IP addresses, or absolute developer workstation home paths.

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
3. **Area / Harness:** `harness:claude`, `harness:antigravity`, `harness:grok`, `area:processes`, `area:nats`, `area:worker`, `area:protobuf`, `capabilities`, `mcp`, `statechart`
4. **Priority:** `priority:p0`, `priority:p1`, `priority:p2` (mirrors `WorkPriorityLane`)
5. **Status:** `status:needs-triage`, `status:needs-probe`, `status:ready-for-agent`, `status:in-progress`, `status:blocked`

Releases use **`MinVer`** SemVer tags:
- Pre-release: `v0.1.0-alpha.1`, `v0.1.0-beta.1`, `v0.1.0-rc.1`
- Stable release: `v0.1.0`, `v1.0.0`

Pushing a `v*` tag triggers [`.github/workflows/publish.yml`](.github/workflows/publish.yml) to verify, pack all 18 packages (`18 .nupkg` + `18 .snupkg`), attest build provenance, publish `.nupkg` artifacts to **GitHub Packages** (`https://nuget.pkg.github.com/iamadamreed/index.json`), and create a GitHub Release with both `.nupkg` and `.snupkg` attached.

## Pull Requests

- Use the provided PR checklist and ensure all CI checks pass (`hygiene-and-format`, `ubuntu-24.04`, `macos-15`).
- PRs are automatically labeled by path via [`.github/labeler.yml`](.github/labeler.yml).
- Keep commits focused and free of unrelated formatting churn.
