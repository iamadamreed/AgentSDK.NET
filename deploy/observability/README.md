# AgentSDK.NET Worker Fleet Observability

Deployment assets for collecting, exporting, visualizing, and alerting on `AgentSdkDiagnostics` telemetry emitted by AgentSDK.NET sessions, process supervisors, account pools, and distributed worker fleets (Issue `#45` / M9.3).

## Contents

- `otel-collector-config.yaml` — OpenTelemetry Collector pipeline receiving OTLP gRPC (`:4317`) and HTTP (`:4318`), enforcing memory limits, preserving semantic and W3C `baggage` dimensions, exporting Prometheus metrics on `:8889`, and forwarding traces and metrics to an upstream OTLP collector/backend.
- `prometheus/agentsdk-alerts.yaml` — Prometheus alerting rules (`agentsdk.worker.fleet` group).
- `grafana/dashboards/agentsdk-worker-fleet.json` — Grafana fleet overview dashboard consuming the Prometheus series listed below.

## Quick Start

### 1. Run the OpenTelemetry Collector

```bash
export OTEL_LISTEN_ADDR=0.0.0.0
export PROMETHEUS_LISTEN_ADDR=0.0.0.0
export OTLP_UPSTREAM_ENDPOINT=otel-backend:4317
export OTLP_INSECURE=false
export DEPLOYMENT_ENVIRONMENT=production

otelcol-contrib --config=deploy/observability/otel-collector-config.yaml
```

| Environment Variable | Default | Purpose |
| --- | --- | --- |
| `OTEL_LISTEN_ADDR` | `0.0.0.0` | Bind address for OTLP gRPC (`:4317`) and HTTP (`:4318`) receivers |
| `OTEL_HEALTH_ADDR` | `0.0.0.0` | Bind address for `health_check` extension (`:13133`) |
| `PROMETHEUS_LISTEN_ADDR` | `0.0.0.0` | Bind address for Prometheus scrape endpoint (`:8889`) |
| `OTLP_UPSTREAM_ENDPOINT` | `otel-backend:4317` | Upstream OTLP gRPC endpoint for traces and metrics |
| `OTLP_INSECURE` | `false` | Disable TLS on the upstream OTLP exporter (local/dev only) |
| `DEPLOYMENT_ENVIRONMENT` | `production` | Inserted as `deployment.environment.name` when absent |

### 2. Wire Your .NET Worker Host

Both the shared `ActivitySource` and `Meter` use `AgentSdkDiagnostics.InstrumentationName` (`"AgentSdk"`):

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource(AgentSdkDiagnostics.InstrumentationName)
        .AddOtlpExporter())
    .WithMetrics(m => m
        .AddMeter(AgentSdkDiagnostics.InstrumentationName)
        .AddOtlpExporter());
```

### 3. Scrape Metrics and Load Alert Rules

Configure Prometheus to scrape `<collector-host>:8889` and load `deploy/observability/prometheus/agentsdk-alerts.yaml` under `rule_files`.

### 4. Import the Grafana Dashboard

Import `grafana/dashboards/agentsdk-worker-fleet.json` into Grafana and point its Prometheus datasource variable at the scraper reading `:8889`.

## `AgentSdkDiagnostics` Instrument Mapping

All instruments are declared in `src/AgentSdk.Abstractions/Diagnostics/AgentSdkDiagnostics.cs` under meter **`AgentSdk`**.

| C# Field | OTel Instrument Name | Type | Unit | Prometheus Series (default OTel translator) | Collector Pipelines | Emitted Metric Tags |
| --- | --- | --- | --- | --- | --- | --- |
| `OperationDuration` | `gen_ai.client.operation.duration` | Histogram (`double`) | `s` | `gen_ai_client_operation_duration_seconds_{bucket,sum,count}` | `metrics` → `prometheus`, `otlp` | `gen_ai.provider.name`, `gen_ai.operation.name`, `error.type` (on error) |
| `TokenUsage` | `gen_ai.client.token.usage` | Histogram (`long`) | `{token}` | `gen_ai_client_token_usage_{bucket,sum,count}` | `metrics` → `prometheus`, `otlp` | `gen_ai.provider.name`, `gen_ai.token.type` (`input`, `output`, `cache_read`, `cache_write`) |
| `ProcessCpuTime` | `process.cpu.time` | Counter (`double`) | `s` | `process_cpu_time_seconds_total` | `metrics` → `prometheus`, `otlp` | `process.host.kind` (`local`); `cpu.mode` supported |
| `ProcessMemoryUsage` | `process.memory.usage` | Histogram (`long`) | `By` | `process_memory_usage_bytes_{bucket,sum,count}` | `metrics` → `prometheus`, `otlp` | `process.host.kind` (`local`) |
| `ProcessLaunches` | `agentsdk.process.launches` | Counter (`long`) | `{process}` | `agentsdk_process_launches_total` | `metrics` → `prometheus`, `otlp` | `process.host.kind` (`local`) |
| `ProcessExits` | `agentsdk.process.exits` | Counter (`long`) | `{process}` | `agentsdk_process_exits_total` | `metrics` → `prometheus`, `otlp` | `process.exit.reason` (`ProcessExitReason` enum name) |
| `ProcessWatchdogKills` | `agentsdk.process.watchdog_kills` | Counter (`long`) | `{kill}` | `agentsdk_process_watchdog_kills_total` | `metrics` → `prometheus`, `otlp` | `watchdog.reason`, `gen_ai.provider.name` (when recorded from `SessionRuntime`) |
| `ProcessReattaches` | `agentsdk.process.reattaches` | Counter (`long`) | `{reattach}` | `agentsdk_process_reattaches_total` | `metrics` → `prometheus`, `otlp` | `reattach.outcome` (`succeeded`, `missed`) |
| `CircuitBreakerTransitions` | `agentsdk.circuit_breaker.transitions` | Counter (`long`) | `{transition}` | `agentsdk_circuit_breaker_transitions_total` | `metrics` → `prometheus`, `otlp` | `circuit_breaker.name`, `circuit_breaker.state` (`Closed`, `Open`, `HalfOpen`) |
| `FlowControlDrops` | `agentsdk.flow_control.drops` | Counter (`long`) | `{event}` | `agentsdk_flow_control_drops_total` | `metrics` → `prometheus`, `otlp` | `gen_ai.provider.name`, `flow_control.kind` |
| `AccountPoolSelections` | `agentsdk.account_pool.selections` | Counter (`long`) | `{selection}` | `agentsdk_account_pool_selections_total` | `metrics` → `prometheus`, `otlp` | `gen_ai.provider.name`, `account.pool.outcome` (`selected`, `exhausted`) |
| `AccountFailovers` | `agentsdk.account_pool.failovers` | Counter (`long`) | `{failover}` | `agentsdk_account_pool_failovers_total` | `metrics` → `prometheus`, `otlp` | `gen_ai.provider.name`, `account.failover.reason` (`pre_output_quota_rejected`, `resume_cooldown`) |

> **Unit suffix note:** The OTel Collector Prometheus translator converts `s` → `_seconds` and `By` → `_bytes`, and strips `{...}` annotation units (`{token}`, `{process}`, `{kill}`, `{reattach}`, `{transition}`, `{event}`, `{selection}`, `{failover}`). If your collector configures `translation_strategy` or `without_units` differently, verify the exported names against `http://<collector-host>:8889/metrics`.

## Semantic Tags & Cardinality Policy

All 23 tag constants on `AgentSdkDiagnostics` are preserved through the Collector `attributes` processor and exported on their respective signal pipelines.

| C# Constant | Tag Key | Signal Placement | Known Values / Notes |
| --- | --- | --- | --- |
| `OperationNameTag` | `gen_ai.operation.name` | Spans & Metrics | e.g., `invoke_agent` |
| `ProviderNameTag` | `gen_ai.provider.name` | Spans & Metrics | Provider identifier (e.g., `claude`, `codex`) |
| `AgentNameTag` | `gen_ai.agent.name` | Spans | Canonical agent slug |
| `ToolNameTag` | `gen_ai.tool.name` | Spans | Tool name |
| `ToolCallIdTag` | `gen_ai.tool.call.id` | **Spans only** | High cardinality — never attach to metrics |
| `ConversationIdTag` | `gen_ai.conversation.id` | **Spans only** | High cardinality (`SessionId` / `RootRunId`) — never attach to metrics |
| `InputTokensTag` | `gen_ai.usage.input_tokens` | Spans | Uncached input token count on `gen_ai.turn` |
| `OutputTokensTag` | `gen_ai.usage.output_tokens` | Spans | Output token count on `gen_ai.turn` |
| `CacheReadTokensTag` | `gen_ai.usage.cache_read.input_tokens` | Spans | Prompt-cache read tokens on `gen_ai.turn` |
| `CacheWriteTokensTag` | `gen_ai.usage.cache_write.input_tokens` | Spans | Combined 5m + 1h prompt-cache write tokens |
| `ErrorTypeTag` | `error.type` | Spans & Metrics | Turn outcome / error classification |
| `TokenTypeTag` | `gen_ai.token.type` | Metrics | `input`, `output`, `cache_read`, `cache_write` |
| `ProcessPidTag` | `process.pid` | **Spans / logs only** | High cardinality — never attach to metrics |
| `ProcessExitReasonTag` | `process.exit.reason` | Metrics | `Normal`, `NonZeroExit`, `Signaled`, `Timeout`, `Crash`, `Oom`, `WatchdogKilled`, `LeaseExpired`, `HolderLost`, `MemoryLimitExceeded`, `OutputLimitExceeded` |
| `ProcessHostKindTag` | `process.host.kind` | Metrics | `local` |
| `CpuModeTag` | `cpu.mode` | Metrics (reserved) | `user`, `system` |
| `WatchdogReasonTag` | `watchdog.reason` | Metrics | `memory_limit`, `handshake_timeout`, `max_process_uptime`, `max_session_lifetime`, `permission_timeout`, `turn_stall`, `turn_timeout` |
| `CircuitBreakerNameTag` | `circuit_breaker.name` | Metrics | Crash-loop breaker partition key |
| `CircuitBreakerStateTag` | `circuit_breaker.state` | Metrics | `Closed`, `Open`, `HalfOpen` |
| `ReattachOutcomeTag` | `reattach.outcome` | Metrics | `succeeded`, `missed` |
| `FlowControlKindTag` | `flow_control.kind` | Metrics | `FlowControlEvent.Kind` (`heartbeat`, `replay_complete`, `resync_required`, `evicted`) or `content_delta` |
| `AccountFailoverReasonTag` | `account.failover.reason` | Metrics | `pre_output_quota_rejected`, `resume_cooldown` (never `AccountId` or email) |
| `AccountPoolOutcomeTag` | `account.pool.outcome` | Metrics | `selected`, `exhausted` (never `AccountId` or email) |

### Distributed Tracing & W3C Baggage

The `traces` pipeline forwards spans emitted by `AgentSdkDiagnostics.ActivitySource` (`"AgentSdk"`) to the upstream OTLP backend:

- `gen_ai.turn` (`SessionRuntime`)
- `agentsdk.workqueue.process` (`NatsWorkQueue`)
- `agentsdk.worker.rpc.create`, `agentsdk.worker.rpc.send`, `agentsdk.worker.rpc.snapshot`, `agentsdk.worker.rpc.control` (`WorkerSessionRpcServer`)

`NatsTracePropagator` propagates W3C `traceparent`, `tracestate`, and `baggage` headers across NATS Core and JetStream hops (`Inject`, `TryExtractContext`, `ExtractBaggage`, `StartConsumerActivity`). The Collector's `attributes` processor leaves W3C `baggage` dimensions intact while inserting `deployment.environment.name`, `service.namespace`, and `telemetry.pipeline` only as non-destructive defaults.

### M12.5 Telemetry Helpers (`#77`)

`AgentSdkDiagnostics` exposes four additional helpers for per-call tracing, inclusive token accounting, and child CLI trace propagation:

- **`RecordInclusiveTokenUsage(...)`:** Records `gen_ai.client.token.usage` with `gen_ai.token.type="input"` **inclusive** of `uncached + cacheRead + cacheWrite5m + cacheWrite1h` while preserving separate `output`, `cache_read`, and `cache_write` measurements (plus optional `gen_ai.operation.name` and `Activity` token tags).
- **`StartLlmRequestActivity(...)`:** Opens a per-call `llm_request` `ActivityKind.Client` span for individual provider requests.
- **`RecordLlmRetryEvent(Activity?, int attempt, string reason)`:** Emits a `llm_request.retry` span event on retries.
- **`ApplyOtelChildEnvironment(IDictionary<string, string> environment, Activity? activity)`:** Populates `TRACEPARENT`, optional `TRACESTATE`, and `OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE=cumulative` on child CLI environments when a trace context is active.

## Prompt-Cache Hit Ratio Formula

In `UsageObservedEvent`, `InputTokens` represents **uncached** input tokens, so the runtime `CacheReadRatio` matches:

```promql
sum by (gen_ai_provider_name) (
  rate(gen_ai_client_token_usage_sum{gen_ai_token_type="cache_read"}[30m])
)
/
clamp_min(
  sum by (gen_ai_provider_name) (
    rate(gen_ai_client_token_usage_sum{gen_ai_token_type=~"input|cache_read|cache_write"}[30m])
  ),
  1
)
```

> **Migration note (`M12.5` `#77`):** Once all callers migrate from uncached `input` measurements to `RecordInclusiveTokenUsage(...)`, update the denominator selector in `prometheus/agentsdk-alerts.yaml` (`AgentSdkPromptCacheHitRatioLow`) from `gen_ai_token_type=~"input|cache_read|cache_write"` to `gen_ai_token_type="input"` so cache tokens are not double-counted.

## Alert Runbook Hints (`prometheus/agentsdk-alerts.yaml`)

| Alert | Severity | Source Signal | Runbook Hint |
| --- | --- | --- | --- |
| `AgentSdkWorkQueueDeadLetterSpike` | `critical` | Companion DLQ exporter (`agentsdk_workqueue_dead_letters_total`)* | Inspect JetStream DLQ payloads and `agentsdk.workqueue.process` traces with `error.type` set; correlate with `agentsdk_flow_control_drops_total` and account pool exhaustion (`account_pool_outcome="exhausted"`). |
| `AgentSdkWorkerHeartbeatStalled` | `critical` | Companion presence exporter (`agentsdk_worker_last_heartbeat_timestamp_seconds`)* | Check worker host liveness, NATS connectivity, and `<P>_WORKERS` KV TTL lease state; inspect `agentsdk_process_reattaches_total{reattach_outcome="missed"}` for orphaned child processes. |
| `AgentSdkTurnCostOrTokenSpike` | `warning` | `gen_ai_client_token_usage_sum` | Break down spike by `gen_ai_token_type` (`input`, `output`, `cache_read`, `cache_write`) and `gen_ai_provider_name`; trace outliers by `gen_ai.turn` spans to isolate runaway loops or oversized tool outputs. |
| `AgentSdkTurnLatencyHigh` | `warning` | `gen_ai_client_operation_duration_seconds_bucket` | Segment p95 by `gen_ai_provider_name` and `gen_ai_operation_name`; check upstream provider status, permission callback waits, and `watchdog_reason="turn_stall"` kills. |
| `AgentSdkCrashLoopBreakerOpen` | `critical` | `agentsdk_circuit_breaker_transitions_total` | Inspect `agentsdk_process_exits_total` grouped by `process_exit_reason` and worker startup logs (missing CLI binary, auth failure, OOM) before allowing half-open probes to resume. |
| `AgentSdkWatchdogKillSurge` | `warning` | `agentsdk_process_watchdog_kills_total` | Group by `watchdog_reason`: `memory_limit` → check `process_memory_usage_bytes` and host cgroups; `turn_stall` / `turn_timeout` → inspect slow tools/upstream stalls; `permission_timeout` → check approval handler latency; `handshake_timeout` → check CLI startup health. |
| `AgentSdkPromptCacheHitRatioLow` | `warning` | `gen_ai_client_token_usage_sum` | Search session notices for `cache.miss_on_resume`; verify system prompt prefixes and tool definitions remain byte-stable across turns and check 5m vs 1h cache TTL expiry patterns. |

*\* Note: `AgentSdkDiagnostics` does not currently expose dedicated built-in BCL counters for work-queue dead-letters or worker heartbeat timestamps. Export `agentsdk_workqueue_dead_letters_total` and `agentsdk_worker_last_heartbeat_timestamp_seconds` from your JetStream/worker-registry metrics bridge (or adjust the two alert expressions to match your NATS exporter series names).*

## Grafana Dashboard Alignment (`grafana/dashboards/agentsdk-worker-fleet.json`)

Recommended dashboard rows map directly to the series above:

1. **Fleet Health & Presence** — worker heartbeat freshness, `agentsdk_process_launches_total`, `agentsdk_process_exits_total` by `process_exit_reason`, `agentsdk_process_reattaches_total` by `reattach_outcome`.
2. **Turn Latency & Errors** — `gen_ai_client_operation_duration_seconds_bucket` p50/p95/p99 by `gen_ai_provider_name`, error rate (`error_type!=""`).
3. **Tokens & Prompt Cache Efficiency** — `gen_ai_client_token_usage_sum` rate by `gen_ai_token_type`, prompt-cache hit ratio gauge/timeseries.
4. **Resilience & Process Containment** — `agentsdk_circuit_breaker_transitions_total` by `circuit_breaker_name`/`circuit_breaker_state`, `agentsdk_process_watchdog_kills_total` by `watchdog_reason`, `process_cpu_time_seconds_total`, `process_memory_usage_bytes_bucket`, `agentsdk_flow_control_drops_total` by `flow_control_kind`.
5. **Account Pool & Failovers** — `agentsdk_account_pool_selections_total` by `account_pool_outcome`, `agentsdk_account_pool_failovers_total` by `account_failover_reason`.
