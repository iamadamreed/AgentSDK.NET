## Summary & Architectural Placement

<!-- Describe what changed, why, and the outermost ring that owns it (Ring 0 / Ring 1 / Ring 2 / Docs / Samples / Tooling). Reference any related ADR or [NEEDS-PROBE] evidence. -->

## Design & Anti-Drift Checklist (ADR 0003)

- [ ] **Job-to-be-done & OSS-pure naming:** Public APIs use model-agnostic names (no raw `Cli*` flags, vendor-specific leaks in non-harness assemblies, or downstream consumer codenames in `src/`, test names, or XML docs).
- [ ] **Ring placement & 3-Harness Rule:** Feature lives in the outermost owning ring; any new `AgentCapabilities.Supports*` flag is supported by `>= 2/3` concrete drivers (or explicitly allowlisted in ADR 0003).
- [ ] **No escape hatches or flat vendor fields:** No `JsonNode`/`JsonElement`/`JsonDocument` in `AgentSdk.Abstractions` and no single-CLI wire fields flattened onto `TurnEvent`/`TurnResult` (use `TurnDiagnostics`).
- [ ] **4-Way Wire & PublicAPI Sync:** `PublicAPI.Unshipped.txt`, source-generated `JsonSerializerContext` (`Options.Converters.Count == 0`), `AgentSdk.Nats` (`NatsSessionCreateRequest` parity), and `session.proto` + mappers updated atomically where applicable.
- [ ] **Strict client symmetry & analyzer hygiene:** No concrete-only `IAgentClient` overloads, no unapproved `#pragma warning disable RS00*`, and no `#pragma warning disable IL*` / `[UnconditionalSuppressMessage]` for AOT/trim warnings.
- [ ] **Conformance & probe evidence:** New CLI/wire claims backed by scrubbed fixtures; every concrete `IHarnessDriver` has a `HarnessConformanceSuite<TDriver>`.

## Verification Checklist

- [ ] Builds cleanly with **0 warnings and 0 errors** on both `net10.0` and `net11.0` (`dotnet build AgentSDK.slnx -c Release`)
- [ ] All test suites pass (`dotnet test --solution AgentSDK.slnx -c Release --no-build`)
- [ ] `AgentSdk.Architecture.Tests` passes (including `ProjectGraphTests`, `ArchitectureBoundaryTests`, and `PublicContractGuardrailTests`)
- [ ] `dotnet format whitespace AgentSDK.slnx --verify-no-changes --no-restore` passes
- [ ] `./scripts/verify-oss-hygiene.sh` and `python3 eng/scripts/verify-skills-lock.py` pass (zero internal, personal, or workstation path references; all markdown links valid)
- [ ] User-facing changes added under `## [Unreleased]` in `CHANGELOG.md` (and curated dated section ready before tagging a release)
