# AgentSDK.NET

**Drive Claude Code, Antigravity, and Grok Build from one .NET API, on your laptop or across a fleet.**

[![CI](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/ci.yml/badge.svg)](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/ci.yml)
[![Publish to GitHub Packages](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/publish.yml/badge.svg)](https://github.com/iamadamreed/AgentSDK.NET/actions/workflows/publish.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4)](global.json)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-Compatible-success)](samples/AgentSdk.AotSmoke)

![AgentSDK.NET: agents, skills, MCP servers and tool policies feed one IAgentClient API, which drives Claude Code, Antigravity and Grok Build, locally or over optional NATS](docs/assets/hero-architecture.svg)

[Quickstart](#60-second-quickstart) · [Scale out](#scale-to-a-fleet) · [Harnesses](#supported-harnesses) · [Packages](#packages) · [Docs](#documentation) · [Try it locally](#try-it-locally)

## Why use it

AgentSDK.NET runs the coding-agent CLIs you already have and gives your app typed sessions, streaming events, and usage data.

- 🔀 **One API, three agents.** Switch between Claude, Antigravity, and Grok by changing one field.
- ✍️ **Write agents and skills once.** They work with every CLI, and the SDK never writes its config into your repo.
- 💤 **Pay no RAM for idle agents.** Sleeping sessions use `0 MB`. Resume or fork them later and keep the prompt cache working for you.
- 🛡️ **Put checks in code, not prompts.** Use build, test, and lockfile-admission gates, SHA-256 CLI pinning, guarded workflows, cross-model review, and OS sandboxing.
- 🚀 **Go from laptop to fleet.** Start with no broker. Add zero-trust NATS (Auth Callout & edge leaf nodes) when you need more machines, and Protobuf when you need other languages.
- ⚡ **Feel at home in .NET.** NativeAOT-compatible across all 18 packages, with 3 bundled Roslyn source generators (`[StronglyTypedId]`, `[GeneratedMcpToolPack]`, `[GeneratedBehaviorTree]`), stack-first `Span<T>` hot paths, and `Microsoft.Extensions.AI` `IChatClient` support.

## 60-second quickstart

**You need** the .NET 10 or 11 SDK, at least one agent CLI (`claude`, `agy`, or `grok`), and a GitHub token with `read:packages`.

**1. Install from GitHub Packages**

```bash
dotnet nuget add source "https://nuget.pkg.github.com/iamadamreed/index.json" --name github-agentsdk \
  --username "<github-username>" --password "<github-pat>" --store-password-in-clear-text

dotnet add package AgentSdk.Extensions.DependencyInjection --prerelease
dotnet add package AgentSdk.Harness.Claude --prerelease
dotnet add package AgentSdk.Harness.Grok --prerelease   # or AgentSdk.Harness.Antigravity
```

**2. Give it credentials**

Sessions are isolated, so they don't use your existing CLI login. Set a token or API key for an account name you choose, here `main`:

```bash
export AGENTSDK_CLAUDE_ACCOUNT_MAIN_TOKEN="<token from: claude setup-token>"
export AGENTSDK_GROK_ACCOUNT_MAIN_API_KEY="<xai-api-key>"
```

**3. Stream, sleep, and fork a session**

```csharp
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Accounts;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddAgentSdk();
services.AddHarnessDriver<ClaudeHarnessDriver>();
services.AddHarnessDriver<GrokHarnessDriver>();
services.AddSingleton<IAccountCredentialStore>(new EnvironmentAccountCredentialStore());
await using var provider = services.BuildServiceProvider();
var client = provider.GetRequiredService<IAgentClient>();

await using var session = await client.CreateSessionAsync(new AgentSessionOptions
{
    WorkingDirectory = "/workspaces/my-repo",
    ProviderOverride = AgentProviderId.Claude, // switch to AgentProviderId.Grok any time
    AccountId = new AccountId("main"),
});

await foreach (var evt in session.StreamTurnAsync("Summarize this repo."))
    if (evt is ContentDeltaEvent delta) Console.Write(delta.DeltaText);

await session.SleepAsync();                       // CLI exits: 0 MB RAM, session saved
await using var fork = await session.ForkAsync(); // branch off with the same history
await fork.SendAsync("Now propose a test plan.");
```

**Already using `Microsoft.Extensions.AI`?** Add `AgentSdk.Extensions.AI` and wrap the same client:

```csharp
using AgentSdk.Extensions.AI;
var chat = client.AsIChatClient(() => new AgentSessionOptions
    { WorkingDirectory = "/workspaces/my-repo", ProviderOverride = AgentProviderId.Claude, AccountId = new("main") });
```

### Scale to a fleet

Add `AgentSdk.Nats` to your app. The session code above stays the same, but the CLIs now run on worker machines.

```csharp
using AgentSdk.Nats.DependencyInjection;

// In your app: no agent CLIs needed here
services.AddAgentSdk(o => o.RegisterLocalProcessHost = false);
services.AddAgentNats(o =>
{
    o.Url = "nats://nats-broker:4222";
    o.UseNatsAgentClient = true; // IAgentClient now talks to the fleet
});
```

Each machine that runs agents hosts `AgentSdk.Worker`. The [worker host sample](samples/AgentSdk.Worker.Host) is a starting point you can copy.

**Optional known-node targeting:** Behavior Trees never need to know which machine owns which step. By default, workers pull effects matching their capabilities and `<P>_META` step ownership tracks `(runId, nodeId) -> (sessionId, ownerWorkerId, workerEpoch)` so resumes, forks, and cancels route back to the owning worker automatically. When a step *does* belong on a specific machine, opt in per leaf (`NodePlacementSpec` + `RoutingMode.StrictHost`):

```csharp
Bt.Sequence(
    Bt.Agent("planner", id: "plan"),                                // any capable worker
    Bt.Agent("builder", id: "build", placement: new()
    {
        RequiredHostCapabilities = ["gpu", "docker"],               // capability-routed
    }),
    Bt.Gate("sign-ios", id: "sign", placement: new()
    {
        TargetWorkerId = new WorkerId("mac-studio-01"),
        StrictTarget = true,                                        // disjoint strict subject, zero failover
    })
);
```

## How it works

![Sessions go from warm to sleep at 0 MB RAM, then resume or fork. Work goes through plan, build, stage gates, cross-model review and ship, with failures returning to build](docs/assets/lifecycle-and-factory.svg)

Use sessions on their own, or combine them with gates and workflows to build a software factory. The [issue-to-PR template](templates/issue-to-pr-factory/README.md) shows the whole pipeline.

## Supported harnesses

A *harness* is the agent CLI that the SDK drives.

| | Claude Code | Antigravity | Grok Build |
|---|:---:|:---:|:---:|
| **CLI** | `claude` | `agy` | `grok` |
| **Package** | `AgentSdk.Harness.Claude` | `AgentSdk.Harness.Antigravity` | `AgentSdk.Harness.Grok` |
| **Protocol** | `stream-json` | ACP v1 | ACP v1 |
| **Sleep, resume, fork, cancel** | ✅ | ✅ | ✅ |
| **Shared agents, skills, and MCP** | ✅ | ✅ | ✅ |
| **Isolated config per session** | ✅ | ✅ | ✅ |
| **Background tasks & autonomous turns** | ✅ | — | ✅ |
| **Several OAuth accounts at once** | ✅ | One at a time\* | ✅ |

<sub>\* `agy 1.6.3` supports file-isolated OAuth per session via `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1` and per-account `HOME` token files (`SupportsConcurrentOAuthAccounts = true`). This cell stays "One at a time" until an opt-in live probe verifies two distinct Google identities and refresh isolation side by side.</sub>

## Packages

Install only what you need. Dependencies point inward, and the core never depends on NATS.

<details>
<summary><b>All 18 NuGet packages</b></summary>

| Ring | Package | What it gives you |
|---|---|---|
| **0 · Core** | `AgentSdk.Abstractions` | Contracts, events, bare-string `[StronglyTypedId]` IDs (`IStronglyTypedId<TSelf>`, `TryParseUtf8`, bundled generator), fast-path STJ serializer (`CanUseSerializeHandler`), and errors |
| | `AgentSdk.Hosting.Processes` | Process hosting, containment, OS sandboxing, crash recovery, SHA-256 CLI pinning, hook shim & credential-swap proxy |
| | `AgentSdk.Harness.Claude` | Claude Code driver (`stream-json`, typed `ClaudeSettingsSpec`/`ClaudeSettingsBuilder`, hooks, `skills`) |
| | `AgentSdk.Harness.Antigravity` | Antigravity driver |
| | `AgentSdk.Harness.Grok` | Grok Build driver |
| | `AgentSdk.Harness.Acp` | Shared base for ACP drivers |
| **1 · Building blocks** | `AgentSdk.Session` | Local client, sessions, and in-memory storage |
| | `AgentSdk.Capabilities` | Portable agents, skills, MCP specs, tool policies, status probes & cache-safe tail context |
| | `AgentSdk.Mcp` | Built-in loopback MCP server (7 tool packs incl. `diagnostics`), multimodal `ImageContentBlock` tool results, `ISessionMcpServerProvider` (`/mcp-custom/{token}/{serverName}`), `[GeneratedMcpToolPack]` generator, zero-transcoding `SseParser`, dictionary dispatch fast path & zero-DOM RPC scanner |
| | `AgentSdk.StageGates` | Build/test, diff-ratchet, lockfile admission, schema, cross-model review, human-approval, `UndoWindow` & triage gates |
| | `AgentSdk.BehaviorTree` | Deterministic Behavior Tree composite workflows, optional `NodePlacementSpec` (`AGBT012`), zero-alloc `readonly record struct` results/cursors, taint/gate verifier, and bundled Roslyn source generator (`0 B` generated fold) |
| | `AgentSdk.WorkQueue` | Priority queues, `RoutingMode.StrictHost`, typed `WorkItemPayloadSerializer` (`ReadOnlySpan<byte>`), zero-alloc `GovernanceAuthToken.TryVerify`, budgets, and subagent limits |
| **2 · Add-ons** | `AgentSdk.Extensions.DependencyInjection` | `AddAgentSdk()` and `AddHarnessDriver()` |
| | `AgentSdk.Extensions.AI` | `IChatClient` adapter |
| | `AgentSdk.Nats` | Distributed sessions (`<P>_EVENTS`), strict-host subjects & `<P>_META` step ownership, `AgentNatsSerializer<T>` direct buffer-writer codec, `CanUseSerializeHandler` `NatsJsonContext`, KV/Object Store, queues, ADR-51 schedules, immutable `pbver` versions, Auth Callout & edge leaves |
| | `AgentSdk.Worker` | Worker daemon for fleet machines |
| | `AgentSdk.Serialization.Protobuf` | Zero-reflection Protobuf v3 wire interop with single-pass span encoding/decoding for hot events |
| | `AgentSdk.Testing` | Fakes, in-memory harness, and fault injection |

</details>

## Documentation

**New here?** Start with the [architecture overview](docs/02-architecture-and-layers.md), then pick an [integration pattern](docs/08-integration-patterns-and-roadmap.md).

<details>
<summary><b>Architecture deep dives and operations guides</b></summary>

| Guide | Read it for |
|---|---|
| [01 · Charter](docs/01-charter-and-first-principles.md) | Goals, non-goals, and verified CLI behavior |
| [02 · Architecture](docs/02-architecture-and-layers.md) | Layers, dependency rules, and core contracts |
| [03 · Harnesses and sessions](docs/03-harness-and-session-engine.md) | Drivers, session lifecycle, and prompt caching |
| [04 · Agents, skills, MCP, and tools](docs/04-universal-agents-skills-mcp-and-tooling.md) | Writing capabilities once for every CLI |
| [05 · Collaboration bus](docs/05-worker-mcp-collaboration-bus.md) | Built-in MCP tools and cross-agent messaging |
| [06 · Gates, workflows, and queues](docs/06-orchestration-gates-and-queues.md) | Orchestration, budgets, and stage gates |
| [07 · NATS](docs/07-nats-distributed-feature.md) | Running a distributed fleet |
| [08 · Integration patterns](docs/08-integration-patterns-and-roadmap.md) | Three reference designs and the roadmap |
| [09 · Developer tooling](docs/09-dev-tooling-skills-and-best-practices.md) | Build, test, and packaging conventions |
| [09b · Testing & pin-bump workflow](docs/09-testing-and-verification.md) | SHA-256 CLI pin-bump re-probe checklist & offline toolchain presets |
| [10 · Implementation tracker](docs/10-implementation-tracker.md) | Milestone status (M0–M12 closed), `1,724` passing tests (`1,746` total), `18` packages + `3` bundled Roslyn generators & benchmarks |
| [ADR 0001](docs/adr/0001-upstream-oss-sdk-readiness-and-keep-vs-adopt.md) | Why we adopted or skipped upstream SDKs |
| [ADR 0002](docs/adr/0002-behavior-tree-composites-and-source-generation.md) | Why we replaced raw statecharts with Behavior Tree composites and source generation |
| [ADR 0003](docs/adr/0003-public-api-design-and-agnostic-parity-guardrails.md) | Public API design, agnostic parity rubric, Ring-placement tree & automated anti-drift guardrails |
| [Templates](templates/README.md) | [Chat gateway](templates/chat-gateway-mcp-bridge/README.md) and [issue-to-PR factory](templates/issue-to-pr-factory/README.md) |
| [Observability](deploy/observability/README.md) | OpenTelemetry, Prometheus alerts, and Grafana dashboard |
| [Changelog](CHANGELOG.md) | Curated release summaries and highlights for every preview and stable release |
| [Engineering rules](CLAUDE.md) | Standing rules for contributors and coding agents |

</details>

## Try it locally

The sample needs no API keys, agent CLIs, or broker:

```bash
dotnet run --project samples/AgentSdk.Sample.Cli -f net11.0

# Run every test (the NATS tests need nats-server or Docker)
dotnet test --solution AgentSDK.slnx -c Release
```

Then copy a starter from [`templates/`](templates/README.md), or set up dashboards with [`deploy/observability/`](deploy/observability/README.md).

## Contributing and license

Contributions are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) to get started and [SECURITY.md](SECURITY.md) to report a vulnerability. AgentSDK.NET is available under the [MIT License](LICENSE).
