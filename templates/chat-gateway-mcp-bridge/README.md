# Chat Gateway & Scoped HTTP MCP Bridge (Pattern 2)

Reference template implementing **Pattern 2** from [08 · Integration Patterns & Implementation Roadmap](../../docs/08-integration-patterns-and-roadmap.md): a stateless gateway backed by `NatsAgentClient` and a scoped `WorkerMcpServer` HTTP MCP bridge that keeps external chat and ticket credentials strictly inside the gateway process.

## Files

- [ChatGatewayBridgeSample.cs](ChatGatewayBridgeSample.cs) — DI composition (`AddAgentSdk`, `AddAgentNats`, `WorkerMcpServer`) and three `ICustomMcpTool` implementations (`channel_respond`, `channel_react`, `ticket_comment`).
- [appsettings.example.json](appsettings.example.json) — example configuration using placeholder hostnames (`nats://nats-broker:4222`), subject prefix `"ag"`, and logical secret key names only.

> Copy these files into your own host project and add package references to `AgentSdk.Abstractions`, `AgentSdk.Extensions.DependencyInjection`, `AgentSdk.Mcp`, and `AgentSdk.Nats`. Do not add a `.csproj` inside `templates/`.

## Architecture

```mermaid
flowchart LR
    subgraph Inbound["External Platforms"]
        Chat["Chat API (Slack / Discord / Mattermost)"]
        Tickets["Ticket / Issue API"]
    end

    subgraph Gateway["Stateless Gateway (Zero CLI Binaries)"]
        Client["NatsAgentClient (IAgentClient)"]
        Mcp["WorkerMcpServer (Streamable HTTP 2026-07-28)"]
        Vault["ICredentialResolver (In-Memory Vault Lookup)"]
        Tools["Custom MCP Tools (channel_respond, channel_react, ticket_comment)"]
    end

    subgraph Fabric["NATS JetStream Fabric (Prefix: ag)"]
        JS["Streams, KV (SESSIONS / WORKERS / CAPABILITIES) & Work Queue"]
    end

    subgraph Fleet["Distributed AgentSdk.Worker Fleet"]
        W1["Worker Node 1 (Claude / Grok)"]
        W2["Worker Node 2 (Antigravity / Claude)"]
    end

    Chat --> Client
    Tickets --> Client
    Client <--> JS
    JS <--> W1
    JS <--> W2
    W1 -.->|"POST /mcp/{token}"| Mcp
    W2 -.->|"POST /mcp/{token}"| Mcp
    Mcp --> Tools
    Tools -->|"ResolveSecretAsync(key)"| Vault
    Tools -->|"HTTPS + Bearer Token"| Chat
    Tools -->|"HTTPS + Bearer Token"| Tickets
```

## Scoped Bridge Tools

| Tool Name | Purpose | Secret Key Referenced |
|---|---|---|
| `channel_respond` | Post a reply to a chat channel or thread. | `chat/slack-bot-token` |
| `channel_react` | Add an emoji reaction to a chat message. | `chat/slack-bot-token` |
| `ticket_comment` | Append a comment to a support ticket or issue. | `tickets/issue-tracker-token` |

## Security Boundary

1. **Zero secrets in worker subprocesses:** The gateway registers only **logical secret key names** (for example `chat/slack-bot-token` and `tickets/issue-tracker-token`). Plaintext tokens are resolved on demand via `ICredentialResolver.ResolveSecretAsync(...)` strictly in-memory inside the gateway right before issuing an outbound HTTP request. They are never serialized onto NATS subjects, stored in config files, returned in tool output, or injected into worker environments.
2. **Zero CLI binaries in the gateway:** Setting `AgentSdkOptions.RegisterLocalProcessHost = false` and `NatsFabricOptions.UseNatsAgentClient = true` ensures the web/chat gateway never spawns local agent CLI processes.
3. **Per-session ephemeral capability tokens:** `WorkerMcpServer.RegisterSession(...)` issues a unique 256-bit base64url route token (`/mcp/{token}` and `/mcp-gateway/{token}/{serverName}`) using stateless Streamable HTTP (`2026-07-28`, `GET` -> `405`, `DELETE` -> `204`). Calling `RevokeSession(binding.Token)` in `finally` immediately invalidates the route (`401 Unauthorized`).
4. **Loopback listener behind private transport:** `WorkerMcpServer` binds `127.0.0.1:0` by design. Expose it to remote workers only through an mTLS / private-ingress reverse proxy that enforces transport authentication and forwards the scoped route token — never expose the listener directly to the public internet.
5. **SSRF, DNS-rebinding, and payload-size hardening:** `McpGateway.CreateSafeHttpHandler(gatewayOptions)` disables automatic redirects, recycles pooled connections every 5 minutes, and blocks loopback (unless explicitly opted in), link-local/IMDS, ULA, and RFC 1918 targets inside `ConnectCallback`. `McpGatewayOptions.MaxRequestBodyBytes` caps request and response payloads at 4 MiB by default.
6. **Least-privilege upstream filtering:** Optional `McpGatewayUpstream` entries attach `CredentialHeaders` in-memory and restrict exposed methods with `McpGatewayFilter.AllowTools` / `DenyTools`.

## Adoption Checklist

- [ ] Copy `ChatGatewayBridgeSample.cs` and `appsettings.example.json` into your host gateway project.
- [ ] Add package references: `AgentSdk.Abstractions`, `AgentSdk.Extensions.DependencyInjection`, `AgentSdk.Mcp`, and `AgentSdk.Nats`.
- [ ] Replace placeholder values in `appsettings.json` (`Nats:Url`, `SubjectPrefix`, `Profile`, `Replicas`, API base URLs) with your environment settings.
- [ ] Implement `ICredentialResolver` against your secret store (for example Azure Key Vault, HashiCorp Vault, or AWS Secrets Manager) using the key names under `GatewayBridge:SecretKeys`.
- [ ] Keep `RegisterLocalProcessHost = false` and `UseNatsAgentClient = true` so the gateway stays stateless and CLI-free.
- [ ] Configure TLS/auth on your NATS connection via `NatsFabricOptions.ConfigureConnection`.
- [ ] Stand up at least one `AgentSdk.Worker.Host` node connected to the same NATS cluster and subject prefix (`"ag"`), and verify `ListWorkersAsync` reports it.
- [ ] Place an mTLS/private-ingress proxy in front of the scoped `/mcp/{token}` route if workers run on separate hosts, and confirm `RevokeSession` returns `401` immediately after a run ends.
- [ ] Roll out per agent behind a feature flag (start with read-only triage agents, then enable write actions such as `channel_respond` and `ticket_comment`).
- [ ] Wire OpenTelemetry export following the [Observability Deployment Guide](../../deploy/observability/README.md).
