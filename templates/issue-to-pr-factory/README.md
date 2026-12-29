# Issue-to-PR Software Factory Template

Reference template for **Pattern 3 (M9.2b, Issue #24)**: an autonomous Issue-to-PR software factory built on AgentSDK.NET's verified Behavior Tree flow, universal agent bundles, deterministic stage gates, cross-model adversarial review, risk-triggered human approval, and pluggable work queues (`InMemoryWorkQueue` or `NatsWorkQueue`).

> **Note:** This directory intentionally contains no `.csproj` file. Copy or reference its files from your own host application or worker service.

## Contents

- [`IssueToPrFactorySample.cs`](IssueToPrFactorySample.cs) — Reference C# composition wiring `SoftwareFactoryFlows.CreateIssueToPrFlow()`, `BehaviorTreeValidator.Validate()`, `ClaudeMarkdownImporter`, `ToolPolicyCompiler`, all stage gates, and `IWorkQueue`.
- [`appsettings.example.json`](appsettings.example.json) — Example configuration using secret environment variable **names** only (never real secret values).
- [`schemas/plan.schema.json`](schemas/plan.schema.json) — JSON Schema Draft 2020-12 contract enforced on `PLAN.json` by `ArtifactSchemaStageGate`.
- [`agents/planner-agent.md`](agents/planner-agent.md) — Read-only planning specialist producing `BRIEF.md`, `PLAN.md`, and `PLAN.json`.
- [`agents/dotnet-expert.md`](agents/dotnet-expert.md) — Implementation engineer requiring `dotnet >=10.0.0`, `git >=2.30.0`, and placement tag `dotnet-build`.
- [`agents/pr-reviewer.md`](agents/pr-reviewer.md) — Read-only independent cross-model reviewer emitting `ReviewVerdict` JSON.
- [`agents/security-auditor.md`](agents/security-auditor.md) — Read-only OWASP, secret, sandbox, and supply-chain auditor emitting `ReviewVerdict` JSON.

## Pipeline Diagram

```mermaid
flowchart LR
    Intake["Intake (triage-agent)"] -->|"triage.ready"| Plan["Plan (planner-agent)"]
    Plan -->|"plan.submitted (PLAN.md)"| PlanGate{"PlanGate (ArtifactSchemaStageGate)"}
    PlanGate -->|"gate.revise (bounded retry)"| Plan
    PlanGate -->|"gate.escalated"| Escalated(["Escalated"])
    PlanGate -->|"gate.approved"| TaskImplement["TaskImplement (dotnet-expert)"]
    TaskImplement -->|"work.ok"| TaskVerifyGate{"TaskVerifyGate (DiffRatchet + build + test)"}
    TaskVerifyGate -->|"verify.fail (bounded retry)"| TaskImplement
    TaskVerifyGate -->|"verify.escalated"| Escalated
    TaskVerifyGate -->|"verify.pass"| CodeReview["CodeReview (pr-reviewer)"]
    TaskVerifyGate -->|"verify.pass"| SecurityAudit["SecurityAudit (security-auditor)"]
    CodeReview -->|"code_review.approved"| Join(("ReviewFanOut Join"))
    SecurityAudit -->|"security_audit.approved"| Join
    Join -->|"review.changes_requested (bounded retry)"| TaskImplement
    Join -->|"review.escalated"| Escalated
    Join -->|"@done.ReviewFanOut"| ShipGate{"ShipGate (HumanApprovalStageGate)"}
    ShipGate -->|"gate.escalated"| Escalated
    ShipGate -->|"gate.approved"| Ship["Ship (release-agent)"]
    Ship -->|"pr.opened_or_merged"| Done(["Done"])
    Ship -->|"ship.escalated"| Escalated
```

## Stage Gates

| Gate | Implementation | What It Enforces | On Failure |
| --- | --- | --- | --- |
| `PlanGate` | `ArtifactSchemaStageGate` | Requires `BRIEF.md`, `PLAN.md`, and `PLAN.json` conforming to [`schemas/plan.schema.json`](schemas/plan.schema.json) (Draft 2020-12). | `FailedRetryable` for missing/invalid artifacts; `FailedTerminal` if artifact store/scope is missing. |
| `TaskVerifyGate` | `CompositeStageGate` | Runs `DiffRatchetStageGate` (protected paths, secrets, `#pragma warning disable`/`[SuppressMessage]`/`[Skip]` ratchets, deleted `*Tests.cs`), `CommandStageGate` (`dotnet build --no-restore -c Release`), and `CommandStageGate` (`dotnet test --no-build -c Release`). | `FailedTerminal` for protected paths or unsafe disk file types; `FailedRetryable` for build/test errors, secrets, or ratchet regressions. |
| `CodeReview` | `CrossModelReviewStageGate` | Launches `pr-reviewer` in a fresh read-only session with only `BRIEF.md`, `PLAN.md`, and `git diff`. Enforces `reviewerProvider != builderProvider`. | `FailedTerminal` if builder provider is missing or equals reviewer provider; `FailedRetryable` on rejected/error verdict. |
| `SecurityAudit` | `CrossModelReviewStageGate` | Launches `security-auditor` in parallel with `CodeReview` to audit OWASP, secrets, sandbox boundaries, and supply-chain risks, emitting `ReviewVerdict` JSON. | `FailedTerminal` if independence fails; `FailedRetryable` on security error findings or invalid JSON. |
| `ShipGate` | `HumanApprovalStageGate` (`AskOnRiskTrigger`) | Auto-approves small low-risk diffs; pauses for human sign-off when changed files/lines exceed thresholds or touch risky globs (`migrations/**`, `auth/**`, `secrets/**`, `*.pem`, `*.key`, `.env*`). | `AwaitingHuman` when a risk trigger fires; `FailedTerminal` on invalid mode. |

## Universal Agent Bundles

All four agent Markdown files import cleanly via `ClaudeMarkdownImporter.ImportAgentFile(...)` and compile deterministically via `ToolPolicyCompiler` across `AgentProviderId.Claude`, `AgentProviderId.Antigravity`, and `AgentProviderId.Grok`.

- Read-only agents (`planner-agent`, `pr-reviewer`, `security-auditor`) declare `tools: [Read, Grep, Glob]` and `disallowedTools: [Edit, Write, Bash]`. `ToolPolicyCompiler` fails closed by explicitly disallowing write, shell, web, and ungranted MCP tools on every provider.
- `dotnet-expert` declares `tools: [Read, Grep, Glob, Edit, Write, Bash]`, `required-toolchains: ["dotnet >=10.0.0", "git >=2.30.0"]`, and `placement-tags: ["dotnet-build"]` so `IWorkQueue` routes builds only to eligible workers.

## Adoption Steps

1. **Copy the template assets** (`agents/`, `schemas/`, `appsettings.example.json`, and `IssueToPrFactorySample.cs`) into your orchestrator repository or worker host project.
2. **Add project references** in your host `.csproj` to:
   - `AgentSdk.Abstractions`
   - `AgentSdk.Capabilities`
   - `AgentSdk.BehaviorTree`
   - `AgentSdk.StageGates`
   - `AgentSdk.WorkQueue`
   - `AgentSdk.Nats` (optional, for distributed `NatsWorkQueue` workers)
3. **Configure distinct providers** so `BuilderProvider != ReviewerProvider` (and optionally assign `SecurityAuditorProvider` to a third provider such as `grok`). Keep credentials in environment variables or a secret manager—only variable names belong in `appsettings.json`.
4. **Customize protected paths and risk triggers** in `appsettings.json` to match your repository layout (workflows, build props, migrations, auth, secrets).
5. **Run single-node or distributed**: pass `distributedQueue: null` to start locally with `InMemoryWorkQueue`, or pass a configured `NatsWorkQueue` to fan out tasks to workers advertising the `dotnet-build` tag and matching toolchains.
6. **Verify Behavior Tree safety at startup**: `IssueToPrFactorySample.Build(...)` invokes `BehaviorTreeValidator.Validate` before accepting work, proving structural soundness, bounded ticks, bounded retry cycles, and compositional workspace-mutation taint and gate-dominance invariants before `Ship`/`Done`.
7. **Optionally pin specific stages to known nodes (`v0.1.0-preview.4`)**: Stages need zero host coupling by default (workers pull matching work by capability and `<P>_META` step ownership routes resumes/forks/cancels back automatically). When a stage must run on a dedicated host, attach `NodePlacementSpec` to `Bt.Agent(...)` / `Bt.Gate(...)` (`TargetWorkerId`, `StrictTarget = true` for zero-failover `RoutingMode.StrictHost`, `RequiredHostCapabilities`, or `PlacementTags`) or pass a `NatsRunCoordinatorOptions.WorkItemEnricher` hook without changing `IssueToPrFactorySample.cs`.
