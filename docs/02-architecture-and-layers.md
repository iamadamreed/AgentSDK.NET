# 02 · Architecture & Layer Boundaries

This document defines the `AgentSDK.slnx` solution structure, strict acyclic dependency rules (enforced by automated `ArchitectureTests`), core value objects, exception hierarchy, and top-level consumer contracts.

---

## 1. Solution & Project Topology (`AgentSDK.slnx`)

Every library project multi-targets **`net10.0;net11.0`** with `Nullable=enable`, `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, and Central Package Management (`Directory.Packages.props`).

```text
AgentSDK.NET/
├── global.json                              # SDK pin + "test": { "runner": "Microsoft.Testing.Platform" }
├── .config/dotnet-tools.json                # Reproducible local/CI tool manifest (dotnet-stryker, etc.)
├── .agents/skills/                          # Pinned MIT dev skills (dotnet/skills, TUnit, etc.)
├── Directory.Build.props                    # UseArtifactsOutput, net10.0;net11.0, Nullable, AnalysisLevel, package metadata
├── Directory.Packages.props                 # CPM + CentralPackageTransitivePinningEnabled + NuGetAuditMode=all
├── BannedSymbols.txt                        # Global bans: DateTime.Now, Thread.Sleep, reflection JsonSerializer
├── BannedSymbols.Processes.txt              # Process.Start ban (excluded only for AgentSdk.Hosting.Processes)
├── AgentSDK.slnx
├── README.md
├── CLAUDE.md
├── docs/
│   ├── 01-charter-and-first-principles.md
│   ├── 02-architecture-and-layers.md
│   ├── 03-harness-and-session-engine.md
│   ├── 04-universal-agents-skills-mcp-and-tooling.md
│   ├── 05-worker-mcp-collaboration-bus.md
│   ├── 06-orchestration-gates-and-queues.md
│   ├── 07-nats-distributed-feature.md
│   ├── 08-integration-patterns-and-roadmap.md
│   ├── 09-dev-tooling-skills-and-best-practices.md
│   ├── 09-testing-and-verification.md
│   ├── 10-implementation-tracker.md
│   └── assets/
│       ├── hero-architecture.png            # 2x retina PNG export of hero architecture diagram
│       ├── hero-architecture.svg            # Vector source of hero architecture diagram
│       ├── lifecycle-and-factory.svg        # Session lifecycle & software-factory flow diagram
│       └── release-update-card.png          # Release summary visual card
├── eng/
│   ├── coverage.settings.xml                # Merged hand-written Cobertura coverage filter
│   ├── probes/                              # Milestone 0 live CLI probe harnesses
│   └── scripts/                             # Dev skills sync/lock & GitHub label sync scripts
├── gen/
│   ├── AgentSdk.Identifiers.SourceGenerator/  # Roslyn generator packed into AgentSdk.Abstractions ([StronglyTypedId])
│   ├── AgentSdk.Mcp.SourceGenerator/          # Roslyn generator packed into AgentSdk.Mcp ([GeneratedMcpToolPack])
│   └── AgentSdk.BehaviorTree.SourceGenerator/ # Roslyn generator packed into AgentSdk.BehaviorTree ([GeneratedBehaviorTree])
├── src/
│   ├── Directory.Build.props                # Library defaults: IsPackable, IsAotCompatible, PublicApiAnalyzers, RS0041 NoWarn
│   ├── AgentSdk.Abstractions/               # Ring 0: ZERO external deps (contracts, events, value objects, errors, bundled ID generator)
│   ├── AgentSdk.Hosting.Processes/          # Ring 0: IProcessHost, LocalProcessHost, LineTransport, JsonRpcConnection
│   ├── AgentSdk.Harness.Acp/                # Ring 0: Shared ACP v1 driver & connection base
│   ├── AgentSdk.Harness.Antigravity/        # Ring 0: agy acp adapter
│   ├── AgentSdk.Harness.Grok/               # Ring 0: grok agent stdio adapter
│   ├── AgentSdk.Harness.Claude/             # Ring 0: claude stream-json adapter
│   ├── AgentSdk.Mcp/                        # Ring 1: Worker HTTP MCP server, McpGateway proxy, 7 tool packs, bundled MCP tool generator
│   ├── AgentSdk.Capabilities/               # Ring 1: Universal Agents, Skills, MCP specs, Tooling, importers & bundle materializer
│   ├── AgentSdk.Session/                    # Ring 1: SessionFold, SessionRuntime actor, PermissionPolicy, DirectAgentClient
│   ├── AgentSdk.StageGates/                 # Ring 1: IStageGate, build/test/diff/ratchet/schema/review/human gates
│   ├── AgentSdk.BehaviorTree/               # Ring 1: Pure Behavior Tree engine, taint/gate verifier, blueprint renderer & bundled source generator
│   ├── AgentSdk.WorkQueue/                  # Ring 1: IWorkQueue, IAgentGovernor, InMemoryWorkQueue, typed payloads & routing contracts
│   ├── AgentSdk.Nats/                       # Ring 2 [Feature]: JetStream/KV/ObjStore/Core NATS, Governor, NatsAgentClient
│   ├── AgentSdk.Worker/                     # Ring 2 [Feature]: Distributed host daemon, registrar, dispatcher, drain
│   ├── AgentSdk.Serialization.Protobuf/     # Ring 2 [Feature]: Optional Protobuf v3 wire interop (agentsdk.*.v1)
│   ├── AgentSdk.Extensions.AI/              # Ring 2 [Feature]: Optional IChatClient / AIFunction bridge
│   ├── AgentSdk.Extensions.DependencyInjection/ # Ring 2 [Feature]: AddAgentSdk(), AddAgentNats(), AddAgentWorker()
│   └── AgentSdk.Testing/                    # Ring 2 [Feature]: FakeAgentClient, InMemoryHarnessDriver, FaultInjectingProcessHost, fixtures
├── samples/
│   ├── Directory.Build.props                # Sample defaults: OutputType=Exe, IsPackable=false
│   ├── AgentSdk.AotSmoke/                   # NativeAOT publish & runtime smoke verification binary
│   ├── AgentSdk.Demo.Web/                   # Interactive web demo application
│   ├── AgentSdk.Worker.Host/                # Standalone runnable distributed worker host
│   └── AgentSdk.Sample.Cli/                 # Local & distributed smoke CLI across all 3 harnesses
└── tests/
    ├── Directory.Build.props                # Test defaults: IsTestProject, IsPackable=false, OutputType=Exe, TUnit
    ├── AgentSdk.Architecture.Tests/         # Automated layer-dependency & boundary guard tests
    ├── AgentSdk.Extensions.Tests/           # Extensions.AI & Extensions.DependencyInjection tests
    ├── AgentSdk.Harness.Tests/              # Shared HarnessConformanceSuite + 7 golden wire fixtures
    ├── AgentSdk.Session.Tests/              # SessionFold, actor, Yield-and-Hibernate, MCP & cache tests
    ├── AgentSdk.BehaviorTree.Tests/         # Behavior Tree engine, parallel/cancel, taint/gate verifier, source gen & in-memory factory
    ├── AgentSdk.LiveProbes.Tests/           # Opt-in scratch-isolated live CLI conformance tests
    └── AgentSdk.Nats.Tests/                 # Ephemeral nats-server -js & Testcontainers.Nats integration tests
```

---

## 2. Dependency Matrix & `ArchitectureTests` Rules

```mermaid
flowchart BT
    Abs["AgentSdk.Abstractions"]
    Proc["AgentSdk.Hosting.Processes"]
    Acp["AgentSdk.Harness.Acp"]
    Agy["AgentSdk.Harness.Antigravity"]
    Grok["AgentSdk.Harness.Grok"]
    Claude["AgentSdk.Harness.Claude"]
    Mcp["AgentSdk.Mcp"]
    Caps["AgentSdk.Capabilities"]
    Session["AgentSdk.Session"]
    Gates["AgentSdk.StageGates"]
    Bt["AgentSdk.BehaviorTree"]
    Queue["AgentSdk.WorkQueue"]
    Nats["AgentSdk.Nats (Feature)"]
    Worker["AgentSdk.Worker (Feature)"]
    Proto["AgentSdk.Serialization.Protobuf (Feature)"]
    ExtAi["AgentSdk.Extensions.AI (Feature)"]
    Testing["AgentSdk.Testing (Feature)"]
    DI["AgentSdk.Extensions.DI"]

    Proc --> Abs
    Acp --> Proc
    Agy --> Acp
    Grok --> Acp
    Claude --> Proc
    Mcp --> Abs
    Caps --> Abs
    Session --> Proc & Mcp & Caps
    Gates --> Abs & Caps
    Bt --> Abs
    Queue --> Abs & Caps & Session
    Nats --> Abs & Proc & Mcp & Gates & Session & Caps & Queue & Bt
    Worker --> Nats & Proc & Mcp & Gates
    Proto --> Abs
    ExtAi --> Abs
    Testing --> Proc & Session
    DI --> Session & Mcp & Caps & Gates & Bt & Queue
```

| Package | Allowed Project/Package Dependencies | Forbidden Dependencies (CI Fail) |
|---|---|---|
| `AgentSdk.Abstractions` | BCL only (+ bundled `AgentSdk.Identifiers.SourceGenerator` analyzer, `PrivateAssets="all"`) | Any `NATS.*`, `Protobuf`, DI, ASP.NET, concrete harnesses |
| `AgentSdk.Hosting.Processes` | `Abstractions` | `NATS.*`, `Session`, `BehaviorTree`, concrete harnesses |
| `AgentSdk.Harness.Acp` | `Abstractions`, `Hosting.Processes` | `NATS.*`, `Session`, `Antigravity`, `Grok`, `Claude` |
| `AgentSdk.Harness.{Antigravity,Grok}` | `Abstractions`, `Hosting.Processes`, `Harness.Acp` | `NATS.*`, `Session`, sibling harnesses |
| `AgentSdk.Harness.Claude` | `Abstractions`, `Hosting.Processes` | `NATS.*`, `Session`, `Harness.Acp`, sibling harnesses |
| `AgentSdk.Mcp` | `Abstractions` (+ BCL HTTP listener & bundled `AgentSdk.Mcp.SourceGenerator` analyzer, `PrivateAssets="all"`) | `NATS.*`, concrete harnesses, `Worker` |
| `AgentSdk.Capabilities` | `Abstractions` | `NATS.*`, EF Core/DB drivers, concrete harnesses |
| `AgentSdk.Session` | `Abstractions`, `Hosting.Processes`, `Mcp`, `Capabilities` | `NATS.*`, `Protobuf`, concrete harnesses |
| `AgentSdk.StageGates` | `Abstractions`, `Capabilities` | `NATS.*`, concrete harnesses |
| `AgentSdk.BehaviorTree` | `Abstractions` (+ bundled `AgentSdk.BehaviorTree.SourceGenerator` analyzer, `PrivateAssets="all"`) | `NATS.*`, `Hosting.Processes`, `Session`, I/O libraries |
| `AgentSdk.WorkQueue` | `Abstractions`, `Capabilities`, `Session` | `NATS.*`, concrete harnesses |
| `AgentSdk.Nats` | `Abstractions`, `Hosting.Processes`, `Mcp`, `Session`, `Capabilities`, `StageGates`, `WorkQueue`, `BehaviorTree`, `NATS.Net`, `NATS.Jwt`, `NATS.NKeys` | Concrete harnesses (`Claude`/`Agy`/`Grok`), `Protobuf` |
| `AgentSdk.Worker` | `Abstractions`, `Hosting.Processes`, `Mcp`, `Capabilities`, `Session`, `StageGates`, `BehaviorTree`, `WorkQueue`, `Nats` | Hardcoded concrete harnesses (resolved via `IEnumerable<IHarnessDriver>`) |
| `AgentSdk.Serialization.Protobuf` | `Abstractions`, `Google.Protobuf` | `NATS.*`, concrete harnesses, `Worker` |
| `AgentSdk.Extensions.AI` | `Abstractions`, `Microsoft.Extensions.AI.Abstractions` | `NATS.*`, concrete harnesses, `Worker` |
| `AgentSdk.Extensions.DependencyInjection` | `Abstractions`, `Hosting.Processes`, `Session`, `Mcp`, `Capabilities`, `StageGates`, `BehaviorTree`, `WorkQueue` (+ `Microsoft.Extensions.DependencyInjection.Abstractions` on `net10.0`) | `NATS.*`, `Protobuf`, concrete harnesses, `Worker` |
| `AgentSdk.Testing` | `Abstractions`, `Hosting.Processes`, `Session` | `NATS.*`, concrete harnesses, test frameworks |

---

## 3. Core Value Objects & Exception Hierarchy

### 3.1 Strongly-Typed Identifiers & Source-Generated Wire Serialization

Every identifier that may appear in a NATS subject token, JetStream stream name, KV key, or directory slot is annotated with **`[StronglyTypedId]`** (`AgentSdk.Abstractions.Identifiers.StronglyTypedIdAttribute`, `ValidateIdentifier = true` by default) and generated at compile time by `gen/AgentSdk.Identifiers.SourceGenerator`:

- Validated at construction time (`^[A-Za-z0-9_-]{1,64}$`). Invalid IDs fail immediately at the type boundary and can never inject wildcards (`.` / `*` / `>`) or path traversal characters.
- Compact **bare-string JSON** wire format (both object values and dictionary keys via `ReadAsPropertyName`/`WriteAsPropertyName`) using the shared NativeAOT-safe generic `StronglyTypedIdJsonConverter<TId>` backed by `IStronglyTypedId<TSelf>` and zero-alloc `TryParseUtf8(ReadOnlySpan<byte>, out TSelf)` (returning cached static singletons for `AgentProviderId`).
- Implements `IStronglyTypedId<T>`, `ISpanParsable<T>`, `ISpanFormattable`, and `IUtf8SpanFormattable` with zero reflection and SIMD `SearchValues` validation in `IdentifierGuard` (`IsValid` / `IsValidUtf8`).
- If a `[StronglyTypedId]` type is serialized by a `JsonSerializerContext` in the **same compilation**, Roslyn emits diagnostic **`AGID002`** unless `[JsonConverter(typeof(StronglyTypedIdJsonConverter<MyId>))]` is placed directly on the struct (because `System.Text.Json`'s source generator runs in parallel and cannot observe generated attributes).
- `AgentSdkJsonContext` keeps `Options.Converters.Count == 0` (property-level `[JsonConverter]` on `SessionSnapshot.AdmittedSendKeys` with pooled `ArrayPool<string>` sorting) so STJ enables `CanUseSerializeHandler == true` across core DTOs; `SystemTextJsonAgentSerializer` sets `SkipValidation = true`, caches default type info via `DefaultTypeInfoCache<T>`, and pools a `[ThreadStatic] Utf8JsonWriter`.
- Hot return/envelope types `TimestampedLine` and `ToolPermissionDecision` are `[StructLayout(LayoutKind.Auto)] readonly record struct`s to eliminate per-line and per-permission-check heap allocations.

Built-in `[StronglyTypedId]` types: `SessionId`, `RunId`, `WorkerId`, `ClientId`, `AccountId`, and `AgentProviderId` (with static constants `Claude`, `Antigravity`, and `Grok`).

### 3.2 Exception Hierarchy

```csharp
namespace AgentSdk.Abstractions.Errors;

public enum AgentErrorCode
{
    Unknown = 0,
    CliNotFound = 1,
    StartupVerificationFailed = 2,
    ProtocolError = 3,
    ProcessFailed = 4,
    SessionNotFound = 5,
    SessionConflict = 6,
    QuotaExceeded = 7,
    BudgetExceeded = 8,
    CapabilityNotSupported = 9,
    PermissionDenied = 10,
    GovernanceViolation = 11,
    FabricUnavailable = 12,
    GateFailed = 13,
    CircuitOpen = 14,
    HostOverloaded = 15,
}

public class AgentSdkException(
    AgentErrorCode code,
    bool isTransient,
    string message,
    Exception? innerException = null) : Exception(message, innerException)
{
    public AgentErrorCode Code { get; } = code;
    public bool IsTransient { get; } = isTransient;
}

public sealed class CliNotFoundException(AgentProviderId provider, string executablePath)
    : AgentSdkException(AgentErrorCode.CliNotFound, isTransient: false,
        $"CLI for '{provider}' not found at '{executablePath}'.")
{
    public AgentProviderId Provider { get; } = provider;
    public string ExecutablePath { get; } = executablePath;
}

public sealed class AgentStartupException(string message, Exception? inner = null)
    : AgentSdkException(AgentErrorCode.StartupVerificationFailed, isTransient: false, message, inner);

public sealed class AgentProtocolException(string message, Exception? inner = null)
    : AgentSdkException(AgentErrorCode.ProtocolError, isTransient: false, message, inner);

public sealed class AgentProcessException(
    int? exitCode,
    string stderr,
    ProcessExitReason reason,
    string message)
    : AgentSdkException(AgentErrorCode.ProcessFailed,
        isTransient: reason is ProcessExitReason.Crash or ProcessExitReason.Oom, message)
{
    public int? ExitCode { get; } = exitCode;
    public string Stderr { get; } = stderr;
    public ProcessExitReason Reason { get; } = reason;
}

public sealed class SessionNotFoundException(SessionId sessionId)
    : AgentSdkException(AgentErrorCode.SessionNotFound, isTransient: false,
        $"Session '{sessionId}' was not found.")
{
    public SessionId SessionId { get; } = sessionId;
}

public sealed class SessionConflictException(SessionId sessionId, string message)
    : AgentSdkException(AgentErrorCode.SessionConflict, isTransient: true, message)
{
    public SessionId SessionId { get; } = sessionId;
}

public sealed class QuotaExceededException(
    AgentProviderId provider,
    AccountId accountId,
    string? limitingWindow,
    DateTimeOffset? resetsAtUtc,
    string message)
    : AgentSdkException(AgentErrorCode.QuotaExceeded, isTransient: true, message)
{
    public AgentProviderId Provider { get; } = provider;
    public AccountId AccountId { get; } = accountId;
    public string? LimitingWindow { get; } = limitingWindow;
    public DateTimeOffset? ResetsAtUtc { get; } = resetsAtUtc;
}

public sealed class BudgetExceededException(decimal spentUsd, decimal limitUsd)
    : AgentSdkException(AgentErrorCode.BudgetExceeded, isTransient: false,
        $"Budget exceeded: spent ${spentUsd:F4} of ${limitUsd:F4} limit.")
{
    public decimal SpentUsd { get; } = spentUsd;
    public decimal LimitUsd { get; } = limitUsd;
}

public sealed class CapabilityNotSupportedException(AgentProviderId provider, string capability)
    : AgentSdkException(AgentErrorCode.CapabilityNotSupported, isTransient: false,
        $"Provider '{provider}' does not support capability '{capability}'.")
{
    public AgentProviderId Provider { get; } = provider;
    public string Capability { get; } = capability;
}

public sealed class FabricUnavailableException(string message, Exception? inner = null)
    : AgentSdkException(AgentErrorCode.FabricUnavailable, isTransient: true, message, inner);
```

**Implemented `ProcessExitReason` Extensions (M5–M6, `#49`/`#23`):**
- `WatchdogKilled = 6` — terminated by startup handshake, stall, turn wall-clock, or max-lifetime watchdog.
- `LeaseExpired = 7` — terminated by `HolderProcessHost` dead-man parent lease expiry after worker disconnect.
- `HolderLost = 8` — detached holder IPC lost unexpectedly.
- `MemoryLimitExceeded = 9` / `OutputLimitExceeded = 10` — killed cleanly on resource or pipe-flood limit breach.

---

## 4. Top-Level Consumer Interfaces

Both local in-process mode (`DirectAgentClient` in `AgentSdk.Session`) and distributed NATS fleet mode (`NatsAgentClient` in `AgentSdk.Nats`) implement the exact same consumer contracts:

```csharp
namespace AgentSdk.Abstractions;

public interface IAgentClient : IAsyncDisposable
{
    Task<IAgentSession> CreateSessionAsync(
        AgentSessionOptions options,
        CancellationToken ct = default);

    Task<IAgentSession> AttachSessionAsync(
        SessionId sessionId,
        SessionAttachOptions? options = null,
        CancellationToken ct = default);

    Task<IAgentSession> ForkSessionAsync(
        SessionId sourceSessionId,
        SessionForkOptions? options = null,
        CancellationToken ct = default);

    Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        CancellationToken ct = default);

    IAsyncEnumerable<AgentEvent> StreamRunAsync(
        AgentRunRequest request,
        CancellationToken ct = default);

    Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(
        CancellationToken ct = default);
}

public interface IAgentSession : IAsyncDisposable
{
    SessionId Id { get; }
    AgentProviderId Provider { get; }
    AgentCapabilities Capabilities { get; }
    SessionSnapshot CurrentSnapshot { get; }

    Task<TurnResult> SendAsync(
        PromptInput prompt,
        SendOptions? options = null,
        CancellationToken ct = default);

    IAsyncEnumerable<AgentEvent> StreamTurnAsync(
        PromptInput prompt,
        SendOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// Replays durable events after <paramref name="afterSequence"/>, then streams live events and volatile deltas.
    /// </summary>
    IAsyncEnumerable<AgentEvent> WatchEventsAsync(
        ulong afterSequence = 0,
        CancellationToken ct = default);

    Task InterruptAsync(CancellationToken ct = default);

    Task ResolveInteractionAsync(
        InteractionResolution resolution,
        CancellationToken ct = default);

    Task<IAgentSession> ForkAsync(
        SessionForkOptions? options = null,
        CancellationToken ct = default);

    Task SleepAsync(CancellationToken ct = default);

    Task CloseAsync(
        SessionCloseReason reason = SessionCloseReason.Completed,
        CancellationToken ct = default);
}
```

### Design Invariants
1. **Zero transport leakage:** Consumers never see `INatsConnection`, `Process`, or ACP JSON-RPC payloads.
2. **One-field provider switching:** `AgentSessionOptions` and `AgentRunRequest` accept a canonical `Agent` slug (e.g., `"dotnet-expert"`, `"pr-reviewer"`) plus an optional `ProviderOverride` (`Claude`, `Antigravity`, or `Grok`) — switching models never requires rewriting skills, MCP configs, or tool policies.
3. **Idempotent sends:** Every `SendAsync` / `StreamTurnAsync` accepts `SendOptions.IdempotencyKey` (auto-generated UUID if omitted) so network retries never double-execute a turn.
4. **Capability discovery, never type-switching:** Consumers check `session.Capabilities.SupportsFork` or `SupportsAudioInput` instead of casting to a provider-specific session class.
5. **Thread-safe snapshot reads:** `CurrentSnapshot` returns an immutable record published atomically by the session actor (or updated by the NATS client proxy's replay loop).
