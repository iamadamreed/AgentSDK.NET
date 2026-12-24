# AgentSDK.NET Reference Templates

Copy-paste reference templates illustrating the canonical production integration patterns described in [08 · Integration Patterns & Implementation Roadmap](../docs/08-integration-patterns-and-roadmap.md).

> **No `.csproj` files here:** `templates/` intentionally contains no project files so these templates stay decoupled from the solution build and package graph. Copy the files you need into your own host application project and add the listed NuGet package references.

## Available Templates

| Template | Pattern | Summary |
|---|---|---|
| [chat-gateway-mcp-bridge/README.md](chat-gateway-mcp-bridge/README.md) | **Pattern 2** · Stateless Web/Chat Gateway + Scoped HTTP MCP Bridge | Stateless `NatsAgentClient` gateway with `RegisterLocalProcessHost = false` exposing scoped `channel_respond`, `channel_react`, and `ticket_comment` tools via `WorkerMcpServer` while keeping external chat/ticket tokens strictly in-memory behind `ICredentialResolver`. |
| [issue-to-pr-factory/README.md](issue-to-pr-factory/README.md) | **Pattern 3** · Event-Driven Issue-to-PR Software Factory | Multi-stage automated workflow pipeline composing human/risk gates, build verification loops, cross-model read-only review, and yield-and-hibernate parking. |

For **Pattern 1** (embedded single-process `DirectAgentClient` with zero broker), see the runnable sample project at `samples/AgentSdk.Sample.Cli/` instead.

## Related Documentation

- [08 · Integration Patterns & Implementation Roadmap](../docs/08-integration-patterns-and-roadmap.md) — architectural comparison of Patterns 1–3 and strangler-fig migration checklist.
- [Observability Deployment Guide](../deploy/observability/README.md) — OpenTelemetry collector configuration, Grafana dashboards, and alert rules for `gen_ai.*` and `process.*` telemetry.

## Conventions

- All sample configs use placeholder hostnames (for example `nats://nats-broker:4222`) and logical secret **key names** (for example `chat/slack-bot-token`) — never plaintext secrets, internal TLDs, or private IP addresses.
- Secret values are resolved strictly in-memory via `ICredentialResolver` inside the gateway or trusted proxy boundary and are never written to disk configs or passed into worker subprocess environments.
