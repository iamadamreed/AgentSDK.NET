# 05 · Worker HTTP MCP Collaboration Bus

This document specifies **`AgentSdk.Mcp`** (Ring 1, zero NATS) — the embedded loopback HTTP MCP server that provides cross-model collaboration, fabric subagents, human-in-the-loop gates, guarded Behavior Tree branch decisions, shared artifacts, and the `McpGateway` proxy identically across **Claude Code**, **Antigravity (`agy`)**, and **Grok Build (`grok`)**.

For canonical `AgentPackage`, `SkillPackage`, `CanonicalMcpServer`, and `ToolPolicySpec` definitions, see [04-universal-agents-skills-mcp-and-tooling.md](04-universal-agents-skills-mcp-and-tooling.md).

---

## 1. Embedded Loopback Endpoint Architecture

Instead of binding to vendor-specific SDK-MCP bridges (`mcp_message`, `_x.ai/mcp/sdk`) or incompatible vendor question/plan/hook RPCs, each host/worker runs **one lightweight `MCP 2026-07-28` stateless Streamable HTTP listener** (`Stateless = true`) bound strictly to loopback:

```text
Built-in & Custom SDK Tool Packs:
  http://127.0.0.1:<ephemeral-port>/mcp/<session-capability-token>

External Upstream MCP Gateway Proxy (auth injection, SSE->HTTP bridge, tool filters):
  http://127.0.0.1:<ephemeral-port>/mcp-gateway/<session-capability-token>/<server-name>
```

> **Current implementation status (M8, `#32` & `#34` — Implemented & Tested):** `WorkerMcpServer` runs on the official `ModelContextProtocol.AspNetCore` (`2.5.0`) stateless Streamable HTTP transport (`HttpServerSessionMode.Stateless`, `MapMcp("/mcp/{token}")`, explicit `ListToolsHandler`/`CallToolHandler`) while keeping `WebApplication.CreateEmptyBuilder` startup speed and canonical deterministic JSON output via `DeterministicSchemaWriter` (pooled `[ThreadStatic]` scratch lists/writer + `JsonMarshal.GetRawUtf8PropertyName` ASCII fast path). `McpGateway` parses SSE streams using zero-transcoding `SseParser.Create<T>` over `RecyclableMemoryStream` (`ReadOnlySequence<byte>` pass-through into `McpJsonRpcHeaderScanner.ParseRequest(ReadOnlySequence<byte>)` and `RecyclableStreamHttpContent`), while retaining stateless raw HTTP forwarding over `ModelContextProtocol.Client.McpClient` to preserve caller request `id`s, avoid extra synthetic `initialize` round-trips per call, enforce pre-flight `-32601` denials and `413` byte caps, and block cross-origin `endpoint` SSRF redirects. The unused `ModelContextProtocol.Extensions.Skills` package reference was removed.

### Key Properties
1. **Zero secrets in agent configs:** The opaque per-session capability token identifies `(SessionId, RunId, AgentSlug, GrantedToolPacks, McpToolFilters)` strictly inside the worker process. It grants zero external credentials.
2. **Scoped tool surface:** A read-only `pr-reviewer` sees only `read_artifact`, `write_artifact`, and `choose_branch` — never `spawn_subagent` or mutating host tools.
3. **Deterministic sorted schemas (prompt-cache invariant):** Tool names, descriptions, and JSON Schema property keys are emitted in **strictly sorted lexicographic order** on every reconnect so `Resume` and `Fork` never invalidate vendor prompt caches.
4. **Universal across all 3 harnesses:** Standard Streamable HTTP MCP (`Stateless = true`, requiring no sticky `Mcp-Session-Id` across `Sleep`/`Resume` cycles) is `[CONFIRMED]` across all three harnesses in M0 `P-05` (`claude 2.1.357` `--mcp-config --strict-mcp-config` `tools/list`, `agy 1.6.3` `call_mcp_tool` → `probe_bus/probe_ping`, and `grok 1.0.116` `use_tool` with `rawInput.tool_name` → `probe_bus/probe_ping`).
5. **Works identically offline or distributed:** Inside unit tests (`DirectAgentClient`), MCP handlers execute against in-memory stores. Inside a distributed fleet (`AgentSdk.Worker`, implemented in **M7/M11**), the exact same handlers publish over NATS + Governor.

---

## 2. Built-In Cross-Model Tool Packs

### Pack 1 · Governed Messaging (`collaboration`)
Replaces single-vendor messaging (like Claude-only `SendMessage`) with cross-model, cross-host peer messaging:

| Tool | Signature | Behavior |
|---|---|---|
| `send_message` | `(to: string, content: string, urgent?: bool) -> { status, messageId, hopRemaining }` | Routes through `IAgentGovernor` (checks roster ACL, stamps unforgeable sender identity, increments hop count, rejects cycles/over-budget sends). Delivers to target session's durable inbox — waking it via `Resume` if asleep. |
| `read_inbox` | `() -> { messages: [{ id, from, sentAtUtc, hopCount, content }] }` | Drains unread governed messages delivered to this session. |
| `broadcast_status` *(M11.3, `#68`)* | `(status: string, summary: string, progressPct?: int) -> { publishedAtUtc }` | Publishes latest status snapshot for this agent to `<p>.status.<runId>.<agentSlug>` (`LastPerSubject` on `<P>_INBOX`) or the in-memory bus so peers and UIs observe progress without polling transcripts. |

#### Ring 1 (In-Memory) vs Ring 2 (NATS JetStream) Handler Mapping *(M11.3–M11.4, `#68`–`#69`)*

| MCP Bus Interface | Ring 1 Broker-Free Default | Ring 2 `AgentSdk.Nats` Backend |
|---|---|---|
| `ICollaborationBusHandler` | `InMemoryCollaborationBusHandler` | `NatsCollaborationBusHandler` over `<P>_INBOX` (`ag.inbox.<sid>`, `ag.status.<runId>.<agentSlug>`, coalesced `p0` wake `wake:{sid}:cursor:{lastAckedSeq}`, batch drain Acked after `SendAdmittedEvent`) |
| `ISubagentBusHandler` | `DirectYieldHandler` (preserves `Brief`, `ArtifactRefs`, `Branch`, `taskPrompt`) | `NatsSubagentBusHandler` + `<P>_META` KV CAS `barrier.<groupId>` (`all`/`quorum`, created pre-enqueue, single-winner wake before child Ack) |
| `IHumanGateBusHandler` | In-memory pending interaction store | `NatsHumanGateBusHandler` over `<P>_GATES` (`DeliverPolicy.LastPerSubject`, preserves `allowFreeText`/`taskDagJson`, resolves via `p0` `session.resolve_interaction`) |
| `IBehaviorDecisionHandler` | In-memory `BehaviorTreeEngine` runner | `NatsRunCoordinator<TState, TInput>` (leaderless OCC fold on `<P>_RUN_IN` with deterministic `fx-<runId>-<seq>-<i>` effect IDs, including `fx.cancel_agent` for parallel sibling short-circuit) |

### Pack 2 · Fabric Subagents (`subagents`)
Enables controlled multi-host, cross-model delegation using any canonical `AgentPackage` slug (details & bounds in [06-orchestration-gates-and-queues.md](06-orchestration-gates-and-queues.md)):

| Tool | Signature | Behavior |
|---|---|---|
| `spawn_subagent` | `(agent: string, brief: string, artifactRefs?: string[], branch?: string) -> { childRunId, sessionId }` | Creates a fresh child session for the named `AgentPackage` on any worker matching its `PlacementTags` and `RequiredToolchains`. |
| `fork_subagent` | `(branchName: string, taskPrompt: string) -> { childSessionId }` | Uses parent's native **`Fork`** (same vendor, same `AccountId`, shared prompt cache) on a new isolated git branch. |
| `spawn_parallel` | `(tasks: [{ agent, brief, artifactRefs?, fork? }], joinPolicy: "all" \| "quorum", quorum?: int) -> { groupId, childIds }` | Enqueues N children simultaneously onto `IWorkQueue`. |
| `await_subagents` | `(childIds: string[]) -> YieldDirective` | Records durable wait and triggers **Yield-and-Hibernate** (`0 MB RAM`). Wakes parent via `Resume` when join condition completes. |

### Pack 3 · Human-in-the-Loop Gates (`human_gates`)
Unifies questions, plan approvals, and sensitive action confirmations across all models:

| Tool | Signature | Behavior |
|---|---|---|
| `ask_human` | `(question: string, options?: [{ id, label, description }], allowFreeText?: bool) -> YieldDirective` | Records durable `InteractionRequestedEvent(kind: "question")` and yields the turn cleanly so the CLI exits (`0 MB RAM`). |
| `submit_plan` | `(title: string, planMarkdown: string, taskDagJson?: string) -> YieldDirective` | Stores plan as a versioned run artifact, raises `InteractionRequestedEvent(kind: "plan_approval")`, and yields cleanly until approved or revised. |
| `request_approval` | `(action: string, detailsJson: string) -> YieldDirective` | Raises `InteractionRequestedEvent(kind: "approval")` and yields cleanly until a human approves or rejects. |

### Pack 4 · Behavior Tree Guarded Decision (`behavior_tree`)
Implements the decide-and-retry loop natively across every harness:

| Tool | Signature | Behavior |
|---|---|---|
| `choose_branch` | `(cue: string, payloadJson?: string) -> { accepted, nextSummary?, guardError?, legalCues? }` | Runs code guards **synchronously inside the MCP handler** against the active `IBehaviorFlow` / `IRunReducer<TState, TInput>`. If a guard fails (missing artifact, illegal cue, budget breach), returns `{ accepted: false, guardError, legalCues }` immediately so the model self-corrects inside the same turn. |

### Pack 5 · Shared Run Artifacts (`artifacts`)
Prevents dragging 150k-token raw transcripts between different models/hosts:

| Tool | Signature | Behavior |
|---|---|---|
| `write_artifact` | `(name: string, contentType: string, content: string) -> { artifactId, sha256, bytes }` | Persists structured handoff docs (`BRIEF.md`, `PLAN.md`, `FINDINGS.json`, `REVIEW.json`) to `IArtifactStore`. |
| `read_artifact` | `(name: string) -> { contentType, content, sha256 }` | Reads a named artifact from the current run scope. |
| `list_artifacts` | `() -> { items: [{ name, contentType, bytes, sha256, createdBy }] }` | Lists all artifacts attached to the current run. |

### Pack 6 · Host Application Tools (`custom`)
Applications register strongly-typed C# tool handlers scoped to a session or agent (for example, chat/ticket adapters such as `channel_respond`, `channel_respond_with_files`, and `channel_react` for Slack, Mattermost, Discord, or GitHub apps). Because the MCP server runs in the gateway or worker proxy, **external bot tokens never enter the agent subprocess environment**.

Custom tools can be authored with zero reflection using the bundled Roslyn generator (`gen/AgentSdk.Mcp.SourceGenerator`): annotate a `partial` class with **`[GeneratedMcpToolPack]`**, methods with **`[McpTool(name, description)]`**, and parameters with **`[McpToolParam(Name, Description, Minimum, Maximum, AllowedValues)]`**. The generator emits canonically sorted JSON Schema constants (`<Method>InputSchemaJson`) and `ICustomMcpTool` dispatch stubs (including a direct `IReadOnlyDictionary<string, JsonElement>?` overload that skips re-serialization and `JsonDocument` parsing) with zero runtime reflection.

All closed MCP response DTOs in `McpJsonContext` carry ordinal **`[JsonPropertyOrder]`** attributes for single-pass canonical serialization (avoiding two-pass DOM canonicalization on hot paths), and inbound JSON-RPC envelopes are inspected with zero-DOM **`McpJsonRpcHeaderScanner.ParseRequest(ReadOnlySpan<byte>)`** (`ParsedMcpRpcRequest`), including requests where `params` precedes `method`.

### Pack 7 · Diagnostics (`diagnostics`, *M12.4 `#76`*)
Exposes read-only runtime health via `IMcpStatusProvider` (implemented by `WorkerMcpServer`) so authorized agents and operators can inspect MCP wiring without touching host secrets:

| Tool | Signature | Behavior |
|---|---|---|
| `mcp_status` | `() -> { isRunning, protocolVersion, activeSessionCount, registeredUpstreamNames }` | Returns server liveness, protocol version, active session count, and lexicographically sorted registered upstream server names. Available only when the `diagnostics` tool pack is granted. |

---

## 3. Yield-and-Hibernate Execution Flow (`0 MB RAM` While Waiting)

Holding a ~600 MB–1 GB CLI process open while waiting 3 hours for a human reply or 15 minutes for child subagents wastes worker RAM and risks CLI tool-call timeouts. **Yield-and-Hibernate** solves both cleanly:

```mermaid
sequenceDiagram
    participant CLI as Agent CLI (Claude / Agy / Grok)
    participant MCP as Worker HTTP MCP Endpoint
    participant RT as SessionRuntime Actor
    participant Store as Journal / NATS Fabric
    participant Ext as Human UI (Web / Chat / CLI) or Child Runs

    CLI->>MCP: Tool call: ask_human("Approve migration 042?")
    MCP->>RT: RecordPendingWait(interactionId, "question", payload)
    RT->>Store: Append InteractionRequestedEvent (durable)
    RT->>Store: Publish SessionStateChangedEvent(WaitingExternal)
    MCP-->>CLI: Tool result: "__YIELD_WAIT__: Pending human reply. End turn cleanly now."
    CLI-->>RT: Turn completes (Outcome = Yielded)
    RT->>CLI: Close process cleanly (0 MB RAM while parked)
    RT->>Store: Append SessionStateChangedEvent(AsleepIdle, sleepReason: "yield")

    Note over Store,Ext: Hours or days may pass · worker restarts survive cleanly
    Ext->>Store: ResolveInteraction(interactionId, "approved", feedback: "Ship with backup")
    Store-->>RT: Deliver resolution + durable wake command
    RT->>CLI: Wake via Resume(vendorSessionId) (cache preserved!)
    CLI->>RT: Continues seamlessly with "[Interaction Resolved: approved] Ship with backup"
```

---

## 4. Zero-Port Cross-Host MCP Tunneling over NATS *(M11.6, `#71`)*

Local CLIs always speak loopback `http://127.0.0.1:<port>/mcp-gateway/{token}/{serverName}` to their host's `WorkerMcpServer`. When an upstream MCP server lives on another peer or gateway host (holding external API/chat tokens in memory), `AgentSdk.Nats` tunnels the call over **Core NATS** so **zero inbound HTTP ports or mTLS reverse proxies** are required:

- **Subject routing:** `ag.mcp.req.<nodeOrPool>.<serverName>`.
- **Unary JSON calls:** `INatsClient.RequestAsync<byte[], byte[]>` using raw byte serialization bounded by `ServerInfo.MaxPayload`.
- **Streaming (SSE / chunked) calls:** Caller creates a reply `NewInbox()` and subscribes with `StopOnEmptyMsg = true`, `IdleTimeout`, and `StartUpTimeout`; responder emits framed chunks carrying `Mcp-Frame`, `Mcp-Seq`, and `Mcp-Content-Type`, terminated by an empty sentinel frame.
- **Security invariants:**
  1. Never transmit the loopback `{token}` over NATS.
  2. Enforce `McpGatewayFilter` on **both** caller and responder sides.
  3. Resolve `CredentialRef` strictly in memory on the owning host via `ICredentialResolver`.
  4. Clamp bodies to `MaxRequestBodyBytes` and frames below `ServerInfo.MaxPayload`.
  5. Keep SSRF-safe `CreateSafeHttpHandler` on the responder and redact errors via `SecretRedactor`.
