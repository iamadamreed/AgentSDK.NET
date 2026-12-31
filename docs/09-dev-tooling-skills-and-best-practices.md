# 09 · .NET 10 / 11 Dev Tooling, Best Practices & Official Agent Skills

This document captures the verified open-source `.NET 10 (LTS) / .NET 11 (STS)` engineering stack, high-performance runtime patterns, static quality gates, testing strategy, GenAI observability conventions, CI/release workflows, and official `.NET` team Agent Skills supporting development of **AgentSDK.NET**.

---

## 1. Official `.NET` Team & Ecosystem Agent Skills

When building and maintaining **AgentSDK.NET** with coding agents (**Claude Code**, **Antigravity**, **Grok Build**), use verified first-party and maintainer-published `agentskills.io` skills:

| Domain | Repository / Source | License / Status | Key Relevant Skills / Plugins |
|---|---|---|---|
| **Core .NET, MSBuild, NuGet, Diag, Test, AI, .NET 11** | [`dotnet/skills`](https://github.com/dotnet/skills) (`dotnet-agent-skills` marketplace) | MIT · Active | **`dotnet`** (Roslyn LSP via `dotnet dnx roslyn-language-server`, `csharp-expert`, `csharp-refactoring`, `dotnet-breaking-changes`); **`dotnet11`** (`process-api-net11` for `SafeProcessHandle.Start` / `Signal(PosixSignal)` / `WaitForExitStatusAsync`, `lightweight-telemetry`, `system-text-json-net11`); **`dotnet-msbuild`** (`directory-build-organization`, `msbuild-modernization`, `msbuild-antipatterns`, `binlog-failure-analysis`, `check-bin-obj-clash`); **`dotnet-nuget`** (CPM `Directory.Packages.props`); **`dotnet-advanced`** (`dotnet-pinvoke` for `setpgid`/`SCM_RIGHTS`, `nuget-trusted-publishing` OIDC); **`dotnet-ai`** (`mcp-csharp-create` for `csharp-sdk` `v2.5.0`, `technology-selection`); **`dotnet-test`** & **`dotnet-test-migration`** (MTP execution, assertion & test-smell audits); **`dotnet-upgrade`** (`dotnet-aot-compat` for `IsAotCompatible`/`IL2xxx`/`IL3xxx`, `migrate-dotnet10-to-dotnet11`); **`dotnet-diag`** (`analyzing-dotnet-performance`, ~50 perf anti-patterns, `microbenchmarking`, async hangs). |
| **TUnit (MTP Testing)** | [`thomhurst/TUnit`](https://github.com/thomhurst/TUnit) | MIT · Active | `tunit` skill (`gh skill install thomhurst/TUnit tunit`): `[Test]`, `[Arguments]`, `[InheritsTests]`, `[GenerateGenericTest]`, async `Assert.That`, parallel-by-default MTP patterns. |
| **Statecharts *(reference; superseded by Behavior Trees)*** | [`statelyai/skills`](https://github.com/statelyai/skills) | MIT · Active | `stately`, `xstate-v5`, `xstate-v6`, `state-management`, `stately-agent` (historical reference; `AgentSdk.BehaviorTree` superseded `AgentSdk.Statechart` — see [ADR 0002](adr/0002-behavior-tree-composites-and-source-generation.md)). |
| **Hosting Samples (Aspire 17+)** | [`microsoft/aspire-skills`](https://github.com/microsoft/aspire-skills) | MIT · Active | `aspire`, `aspireify`, `aspire-init` — registered dynamically via `aspire agent init` (do not vendor stale copies). |
| **Roslyn Analyzers & Code Fixes** | [`github/awesome-copilot`](https://github.com/github/awesome-copilot) | MIT · Active | `roslyn-analyzers` (`DiagnosticAnalyzer`, `CodeFixProvider`, `IIncrementalGenerator`, `IOperation`). |
| **NuGet-Distributed Skills** | `dnx skills` / `nuget-skills` (.NET 10+) | Active | Resolves `skills/<name>/SKILL.md` shipped inside `.nupkg` archives or Git repos. |
| **Dynamic MCP Skills Serving** | `ModelContextProtocol.Extensions.Skills` (`v2.5.0`) | MIT · Experimental (`MCPEXP005`) | Implements `SEP-2640` (`io.modelcontextprotocol/skills`) for `skills/list`, `skills/get`, and SHA-256 verifiable resources. |

### Cross-Harness Repository Discovery Layout
- Vendor curated, commit-pinned MIT skills under **`.agents/skills/<name>/SKILL.md`** (natively discovered by Antigravity and Grok Build).
- Symlink **`.claude/skills -> ../.agents/skills`** (or install first-party marketplaces via `/plugin marketplace add dotnet/skills` in Claude Code, bridging its `.agents/skills` auto-discovery gap).
- **Note:** `plugins/dotnet-experimental` in `dotnet/skills` was retired; install only stable domain plugins.

> **Supply-Chain Security Rule (`skills.sh` `LeaderboardCoup`):** Never install skills from unverified `skills.sh` leaderboard entries (documented infostealer / spoofed-name supply-chain campaign). Source skills strictly from verified official GitHub organizations (`dotnet/*`, `microsoft/*`, `thomhurst/TUnit`, `statelyai/skills`, `github/awesome-copilot`), pin commit SHAs, and audit `SKILL.md` plus every file in `scripts/` before allowing execution.

---

## 2. Solution, MSBuild, Multi-Targeting, AOT & NuGet Packaging

| Concern | Recommended Configuration | Rationale / Verified Pitfall |
|---|---|---|
| **Solution Format** | `AgentSDK.slnx` (`dotnet new slnx` / `dotnet sln migrate`) | Clean XML format with minimal merge conflicts; never rename `.sln` manually. |
| **SDK & Test Runner Pin** | `global.json` with `"test": { "runner": "Microsoft.Testing.Platform" }` | `dotnet.config` was removed in `.NET 10 RC2+`. MTP mode is all-or-nothing per invocation (no mixing VSTest + MTP); `.NET 11` adds `DOTNET_TEST_RUNNER` env override. |
| **Unified Build Output** | `Directory.Build.props`: `<UseArtifactsOutput>true</UseArtifactsOutput>` | Centralizes `bin/`, `obj/`, `publish/`, and `package/` into `artifacts/` (single `.gitignore` entry). Place root `Directory.Build.props` to stop upward MSBuild walks. |
| **MSBuild Layering** | Root `Directory.Build.props` + scoped `src/Directory.Build.props`, `tests/Directory.Build.props`, `samples/Directory.Build.props` | Keep shared repo defaults at root and scope `IsPackable`, `IsAotCompatible`, `PublicApiAnalyzers`, `IsTestProject`, and `OutputType` cleanly per folder without a root `Directory.Build.targets`. |
| **CPM & Security Audit** | `Directory.Packages.props`: `<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>`, `<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>`, `<NuGetAuditMode>all</NuGetAuditMode>` | Eliminates version drift; transitive pinning prevents silent downgrade (`NU1109`); `NuGetAuditMode=all` audits transitive graphs. |
| **Multi-Targeting (`net10.0;net11.0`)** | Default per-TFM `<LangVersion>` (C# 14 on `net10.0`, C# 15 on `net11.0`) | Do **not** force `<LangVersion>15</LangVersion>` on `net10.0`. Guard C# 15 features (`union`, `closed`) with `#if NET11_0_OR_GREATER`. |
| **`.NET 11` Framework Pruning (`NU1510`)** | Conditional `<PackageReference>` with `Condition="'$(TargetFramework)' != 'net11.0'"` | `Microsoft.Extensions.Logging.Abstractions` and `Diagnostics.Abstractions` are bundled in the `net11.0` base shared framework. |
| **AOT & Trim Readiness** | `<IsAotCompatible>true</IsAotCompatible>` + `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>` on libraries | Automatically enables `IsTrimmable`, `EnableTrimAnalyzer`, and `EnableAotAnalyzer`. Pair with `EnableConfigurationBindingGenerator=true` where binding config. |
| **SourceLink & Symbols** | **Built-in SDK SourceLink** + `<PublishRepositoryUrl>true</PublishRepositoryUrl>`, `<EmbedUntrackedSources>true</EmbedUntrackedSources>`, `<IncludeSymbols>true</IncludeSymbols>`, `<SymbolPackageFormat>snupkg</SymbolPackageFormat>` | Do **not** add `Microsoft.SourceLink.GitHub` on `.NET 8–11+` SDKs (built in). Push both `.nupkg` and `.snupkg` to keep `.nupkg` lean. |
| **Deterministic CI Builds** | `<ContinuousIntegrationBuild Condition="'$(GITHUB_ACTIONS)' == 'true'">true</ContinuousIntegrationBuild>` | Gate strictly on CI env vars so local debugger PDB source paths remain intact. |
| **Versioning & Reproducibility** | `MinVer` (`8.0.0`, `PrivateAssets="all"`) + `DotNet.ReproducibleBuilds` (`2.0.5`) | `MinVer` needs `fetch-depth: 0` in CI (use `MinVerDefaultPreReleaseIdentifiers`, not removed `MinVerDefaultPreReleasePhase`). |
| **Tool Manifest** | `.config/dotnet-tools.json` + `dotnet tool restore` / `dnx` | Pins repo-local CLI tools (`dotnet-stryker`, formatters, inspectors) reproducibly for both devs and CI. |

---

## 3. Four-Plane Static Quality, Public API & Architecture Enforcement

| Plane | Packages / Properties (Verified 2026) | What It Enforces |
|---|---|---|
| **1. Compiler & SDK Analyzers** | `<AnalysisLevel>10.0-recommended</AnalysisLevel>`, `<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<CodeAnalysisTreatWarningsAsErrors>true</CodeAnalysisTreatWarningsAsErrors>`, `<GenerateDocumentationFile>true</GenerateDocumentationFile>` | Avoid unpinned `latest-all` (SDK upgrades introduce new `CAxxxx` rules that break builds unexpectedly). Promote targeted rules in `.editorconfig` and keep `CS1591` active on public library APIs. |
| **2. Public API & Package Compat** | `Microsoft.CodeAnalysis.PublicApiAnalyzers` (`5.6.0`) + `<EnablePackageValidation>true</EnablePackageValidation>` (`PackageValidationBaselineVersion`) | `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` catch unintentional public API drift at compile time (`RS0016`/`RS0017`); `ApiCompat` validates binary/source compatibility and multi-TFM consistency during `dotnet pack`. |
| **3. Banned APIs & Async Safety** | `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`5.6.0`), `Meziantou.Analyzer` (`3.0.359`), `Microsoft.VisualStudio.Threading.Analyzers` (`18.13.4`) | `BannedSymbols.txt` bans `DateTime.Now`/`DateTimeOffset.Now` (enforcing `TimeProvider`), `Thread.Sleep`, and reflection `JsonSerializer` overloads. `BannedSymbols.Processes.txt` bans `System.Diagnostics.Process` everywhere **except** `AgentSdk.Hosting.Processes`. `VSTHRD*` catches deadlocks and unawaited tasks. |
| **4. Dual Architecture Guards** | `TngTech.ArchUnitNET` (`0.13.5`) **+** MSBuild/`project.assets.json` graph checks | Replaces unmaintained `NetArchTest.Rules` (`1.3.2`). Because Roslyn prunes unused references from PE `AssemblyRef` metadata, **IL tests alone cannot catch forbidden `<PackageReference>`s** — pair `ArchUnitNET` with `.csproj`/`project.assets.json` checks guaranteeing Ring 0/1 never reference `NATS.Net` or sibling concrete drivers. |

---

## 4. High-Performance Runtime, Concurrency & Process I/O Patterns

1. **Zero-Copy UTF-8 Framing (`System.IO.Pipelines` + `System.Text.Json`):**
   - Wrap `Process.StandardOutput.BaseStream` / `Socket` in `PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: 4096, leaveOpen: true))` and scan `\n` delimiters via `SequenceReader<byte>` into `Utf8JsonReader` — eliminating UTF-16 `StreamReader.ReadLineAsync()` string allocations.
   - Reuse a single `Utf8JsonWriter` via `writer.Reset(pipeWriter)` on the write path.
   - Use `.NET 10` `JsonSerializer.DeserializeAsync(PipeReader)` + `JsonSerializerOptions.Strict` (`AllowDuplicateProperties = false`) and `.NET 11` native JSON Lines streaming (`SerializeAsyncEnumerable(..., topLevelValues: true)`).
   - **Never mix** `BeginOutputReadLine()` / `StreamReader` with `BaseStream` + `PipeReader`.
   - *If using `StreamJsonRpc` (`2.26.154`):* avoid Newtonsoft `JsonMessageFormatter` for NativeAOT; use `SystemTextJsonFormatter` with `JsonSerializerContext` and `<EnableStreamJsonRpcInterceptors>true</EnableStreamJsonRpcInterceptors>`.
2. **Single-Writer Actor Loops & Lock-Free Snapshots:**
   - Drain session commands through `Channel.CreateBounded<T>` (`SingleReader = true`, `SingleWriter = false`, `FullMode = BoundedChannelFullMode.Wait`, `AllowSynchronousContinuations = false`) for exact backpressure.
   - Use `System.Threading.Lock` (`.NET 9/10+`) for synchronous critical sections.
   - Publish immutable `SessionSnapshot` objects via `Interlocked.Exchange` / `CompareExchange` and read lock-free via `Volatile.Read`.
   - Implement `IAsyncDisposable` teardown by calling `writer.TryComplete()`, `await cts.CancelAsync()`, and awaiting background loops with `Task.WhenAll(...).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)` (non-generic `Task`, satisfying `CA2261`) — zero deadlocks, zero `UnobservedTaskException`.
3. **Cross-Platform Process Supervision & Unix Domain Sockets:**
   - Always drain redirected `StandardOutput` and `StandardError` concurrently (`Task.WhenAll`) to prevent OS pipe-buffer deadlocks.
   - Prefer Unix `setpgid` + `kill(-pgid, signal)` and Windows Job Objects over `Process.Kill(entireProcessTree: true)` alone (which suffers tree-walk PID-reuse races and orphaned grandchildren).
   - On `net11.0`, adopt `SafeProcessHandle.Start`, `SafeProcessHandle.Signal(PosixSignal)`, and `Process.WaitForExitStatusAsync()`.
   - For local IPC (`Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)`): keep paths well under `sun_path` limits (`104` bytes on macOS/BSD, `108` on Linux), unlink stale sockets before `Bind`, and tighten permissions via `File.SetUnixFileMode`.

---

## 5. Testing, Determinism, Golden Fixtures, Coverage & Mutation

| Capability | Recommended Tool (Verified Late 2026) | Key Configuration & Rules |
|---|---|---|
| **Test Framework & Runner** | **`TUnit` (`1.95.7`)** on **`Microsoft.Testing.Platform` (`2.5.3`)** | `<OutputType>Exe</OutputType>`, zero-reflection source-gen discovery, day-one NativeAOT. Decorate derived `HarnessConformanceSuite<THarness>` classes with **`[InheritsTests]`** (`TUnit0030`) or `[GenerateGenericTest]`. |
| **Deterministic Time & Timers** | **`Microsoft.Extensions.TimeProvider.Testing`** (`10.11.1` / `11.1.0`) | Inject `TimeProvider` everywhere (enforced by `BannedSymbols.txt`). Use `FakeTimeProvider` to test idle `Sleep` timers, `10s AckProgress` loops, and `<5m` fork cache windows in 1ms. Start SUT, verify `!task.IsCompleted`, then step `Advance()` one interval at a time with `Task.Yield()`. |
| **Golden Wire/State Fixtures** | **`JsonNode.DeepEquals` + deterministic scrubbers** | License-clean, zero-reflection, AOT-friendly golden NDJSON/ACP frame assertions. *(Avoid `Verify` v33+ in permissive MIT repos because post-Sep-2026 builds include a `SponsorCheck` OSMF fee for revenue-generating organizations.)* |
| **NATS Integration Tests** | **`Testcontainers.Nats` (`4.17.0`)** + local `nats-server` fallback | `NatsBuilder` gives dynamic ports and Linux container parity; support ephemeral local `nats-server -js` when Docker is absent. |
| **Code Coverage** | **`Microsoft.Testing.Extensions.CodeCoverage` (`18.12.0`)** | Native MTP v2 coverage (`dotnet test -- --coverage --coverage-output-format cobertura --coverage-settings eng/coverage.settings.xml`, excluding generated code and `[ExcludeFromCodeCoverage]`). |
| **Mutation Testing** | **`dotnet-stryker` (`5.2.0`)** | Run with **`--test-runner mtp`** (keeps MTP runner alive across mutants with internal filtering). |
| **Micro-Benchmarks** | **`BenchmarkDotNet` (`0.15.8`)** | Benchmark `BehaviorTree` dynamic/generated folds, STJ/Protobuf serialization, `SessionFold`, `System.IO.Pipelines` NDJSON framing, MCP dispatch, and `StageGates`. |

---

## 6. GenAI Observability (`gen_ai.*`), `Microsoft.Extensions.AI` Seam & OSS CI/Release

### 6.1 Zero-SDK-Dependency Observability (`gen_ai.*`)
- Libraries emit **only** BCL `ActivitySource`, `Meter` (`IMeterFactory`), and `[LoggerMessage]` (`Microsoft.Extensions.Logging.Abstractions` — conditionally referenced for `net10.0` only to avoid `NU1510` on `net11.0`). Never pull OpenTelemetry SDKs or exporters into core libraries.
- Always null-check `ActivitySource.StartActivity(...)` and avoid high-cardinality metric tags (no raw prompts, user IDs, or unique session IDs on metrics).
- Follow **`open-telemetry/semantic-conventions-genai` (`1.42+`)**:
  - `gen_ai.operation.name` (`invoke_agent`, `execute_tool`)
  - `gen_ai.provider.name`, `gen_ai.agent.name`, `gen_ai.tool.name`, `gen_ai.tool.call.id`, `gen_ai.conversation.id`
  - `gen_ai.usage.input_tokens` (**inclusive** of cached tokens), `gen_ai.usage.output_tokens`
  - `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_write.input_tokens` *(renamed from deprecated `cache_creation`)*
  - `gen_ai.client.operation.duration`

### 6.2 Optional `AgentSdk.Extensions.AI` Seam
- Keep Rings 0–1 independent of `Microsoft.Extensions.AI.Abstractions` (`10.11.1` / `11.1.0`) because CLI-wrapped harnesses own their own subprocess tool loops, resume state, and prompt caches.
- Expose an optional thin Ring 2 package **`AgentSdk.Extensions.AI`** providing `AsIChatClient()` and `AIFunction` tool bridging for Microsoft Agent Framework consumers.

### 6.3 2026 OSS GitHub Actions, Pre-Commit & NuGet Publishing
- **Node 24 runner baseline** (GitHub removed Node 20 runners on September 16, 2026): use **`actions/checkout@v6`** (`fetch-depth: 0` for `MinVer` + Gitleaks), **`actions/setup-dotnet@v6`**, and **`gitleaks/gitleaks-action@v3`**.
- **CI matrix:** `build-test-pack` across `ubuntu-24.04`, `macos-15-intel`, and `windows-latest` running restore → build (`TreatWarningsAsErrors`) → `TUnit` (`--coverage`) → `ArchitectureTests` → `dotnet pack` (`EnablePackageValidation`), plus `hygiene-and-format` and `native-aot-smoke` (`ubuntu-24.04`).
- **Publishing:** Current releases in [`.github/workflows/publish.yml`](../.github/workflows/publish.yml) push `.nupkg` artifacts to **GitHub Packages** (`https://nuget.pkg.github.com/iamadamreed/index.json`) with build provenance attestations (`actions/attest-build-provenance@v4`) and attach both `.nupkg` and `.snupkg` to the GitHub Release. When also publishing to **NuGet.org**, use Trusted Publishing (OIDC) via **`NuGet/login@v1`** (`permissions: id-token: write`, NuGet profile username, exact repo/workflow/environment policy) — **zero long-lived NuGet API keys** in repository secrets.
- **Local Pre-Commit (`lefthook` `v2.3+`):**
  - `gitleaks git --pre-commit --staged` *(avoid deprecated `gitleaks protect` / `detect` flags)*
  - `dotnet format --verify-no-changes`
  - OSS zero-leakage check verifying no personal/internal strings or absolute home paths enter commits.
