using System.Diagnostics;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Mcp;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Mcp;
using AgentSdk.Nats.Orchestration;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Security;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Services;
using AgentSdk.Nats.Telemetry;
using AgentSdk.StageGates;
using AgentSdk.WorkQueue;
using NATS.Client.Core;

namespace AgentSdk.AotSmoke;

internal static class NatsSmokeScenarios
{
    public static void VerifyM7NatsAotSmoke(DateTimeOffset timestamp)
    {
        string poolSubject = VerifyM7FabricSpecsAndSubjects();
        VerifyM7TracePropagation();
        VerifyM7JsonRoundTrips(poolSubject, timestamp);
    }

    private static string VerifyM7FabricSpecsAndSubjects()
    {
        SubjectRegistry subjects = new("aot-pref");
        StreamSpec streamSpec = new()
        {
            Name = subjects.WorkQueueStream,
            Subjects = [subjects.WorkQueueAllWildcard()],
            Storage = StreamStorage.Memory,
            Retention = StreamRetention.WorkQueue,
            Discard = StreamDiscard.New,
            MaxAge = FabricLimits.UnlimitedDuration,
            MaxBytes = 16 * 1024 * 1024,
            MaxMsgs = FabricLimits.Unlimited,
            MaxMsgSize = 1024 * 1024,
            DuplicatesWindow = TimeSpan.FromMinutes(2),
            Replicas = 1,
        };
        streamSpec.Validate();

        string poolSubject = subjects.WorkQueuePoolSubject("prod", "linux", "claude", WorkPriorityLane.P0Interactive);
        if (!poolSubject.StartsWith("aot-pref.fx.pool.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"SubjectRegistry produced unexpected subject: {poolSubject}");
        }

        return poolSubject;
    }

    private static void VerifyM7TracePropagation()
    {
        using ActivityListener listener = new();
        listener.ShouldListenTo = static source => string.Equals(source.Name, "AgentSdk", StringComparison.Ordinal);
        listener.Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded;
        ActivitySource.AddActivityListener(listener);

        using Activity parent = new("aot-parent");
        parent.SetIdFormat(ActivityIdFormat.W3C);
        parent.TraceStateString = "vendor=agentsdk";
        parent.AddBaggage("tenant", "aot-smoke");
        parent.Start();

        NatsHeaders headers = new();
        NatsTracePropagator.Inject(parent, headers);
        IReadOnlyDictionary<string, string> extractedBaggage = NatsTracePropagator.ExtractBaggage(headers);
        if (!extractedBaggage.TryGetValue("tenant", out string? tenant)
            || !string.Equals(tenant, "aot-smoke", StringComparison.Ordinal)
            || !headers.TryGetLastValue(NatsTracePropagator.TraceParentHeader, out string? tp)
            || string.IsNullOrWhiteSpace(tp))
        {
            throw new InvalidOperationException("NatsTracePropagator failed to inject/extract W3C trace context or baggage.");
        }

        parent.Stop();
    }

    private static void VerifyM7JsonRoundTrips(string poolSubject, DateTimeOffset timestamp)
    {
        WorkItem item = new()
        {
            Id = "aot-item-1",
            IdempotencyKey = "aot-idem-1",
            RootRunId = new RunId("aot-run-1"),
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            PayloadType = "turn",
            PayloadJson = "{\"hello\":\"aot\"}",
            RequiredProvider = AgentProviderId.Claude,
        };
        NatsWorkItemEnvelope envelope = new(item, poolSubject, IsHostAffinity: false, OriginalPreferredWorkerId: null, timestamp);
        byte[] envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, NatsJsonContext.Default.NatsWorkItemEnvelope);
        NatsWorkItemEnvelope? rtEnvelope = JsonSerializer.Deserialize(envelopeBytes, NatsJsonContext.Default.NatsWorkItemEnvelope);
        if (rtEnvelope is null || !string.Equals(rtEnvelope.Item.Id, item.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("NatsWorkItemEnvelope JSON round-trip failed.");
        }

        NatsSessionCreateRequest createReq = new()
        {
            SessionId = "aot-sess-1",
            AgentSlug = "dotnet-expert",
            PreferredProvider = "claude",
            ClientId = "cli-1",
        };
        string reqJson = JsonSerializer.Serialize(createReq, NatsJsonContext.Default.NatsSessionCreateRequest);
        NatsSessionCreateRequest? rtReq = JsonSerializer.Deserialize(reqJson, NatsJsonContext.Default.NatsSessionCreateRequest);
        if (rtReq is null || !string.Equals(rtReq.SessionId, "aot-sess-1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("NatsSessionCreateRequest JSON round-trip failed.");
        }

        NatsQuotaRecord quota = new("claude", "acct-1", timestamp.AddMinutes(5), timestamp);
        string quotaJson = JsonSerializer.Serialize(quota, NatsJsonContext.Default.NatsQuotaRecord);
        NatsQuotaRecord? rtQuota = JsonSerializer.Deserialize(quotaJson, NatsJsonContext.Default.NatsQuotaRecord);
        if (rtQuota is null || !string.Equals(rtQuota.AccountId, "acct-1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("NatsQuotaRecord JSON round-trip failed.");
        }

        NatsWorkerHeartbeatRecord hb = new(
            new WorkerCapabilityAdvertisement
            {
                WorkerId = new WorkerId("w-aot"),
                SupportedProviders = [AgentProviderId.Claude],
                HeartbeatExpiresAtUtc = timestamp.AddSeconds(30),
            },
            timestamp,
            Os: "linux",
            Profile: "prod");
        string hbJson = JsonSerializer.Serialize(hb, NatsJsonContext.Default.NatsWorkerHeartbeatRecord);
        NatsWorkerHeartbeatRecord? rtHb = JsonSerializer.Deserialize(hbJson, NatsJsonContext.Default.NatsWorkerHeartbeatRecord);
        if (rtHb is null || !string.Equals(rtHb.Advertisement.WorkerId.Value, "w-aot", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("NatsWorkerHeartbeatRecord JSON round-trip failed.");
        }
    }

    public static async Task VerifyM11NatsMcpAndMicroAotSmokeAsync()
    {
        AotServiceCollection services = [];
        services.AddAgentNats(opts =>
        {
            opts.SubjectPrefix = "aot-m11";
            opts.Storage = StreamStorage.Memory;
        });

        if (services.All(static sd => sd.ServiceType != typeof(INatsSerializerRegistry)))
        {
            throw new InvalidOperationException("AddAgentNats did not register INatsSerializerRegistry.");
        }

        SubjectRegistry subjects = new("aot-m11");
        string mcpSubject = subjects.McpRequestSubject("gw-1", "echo");
        if (!string.Equals(mcpSubject, "aot-m11.mcp.gw-1.echo.req", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected MCP request subject: {mcpSubject}");
        }

        NatsHeaders headers = new();
        McpGatewayFilter filter = new()
        {
            AllowTools = new HashSet<string>(StringComparer.Ordinal) { "read_file" },
            DenyTools = new HashSet<string>(StringComparer.Ordinal) { "delete_all" },
        };
        NatsMcpStreamChunkHeaders.ApplyFilterHeaders(headers, filter);
        McpGatewayFilter? decodedFilter = NatsMcpStreamChunkHeaders.ReadFilterHeaders(headers);
        if (decodedFilter is null || !decodedFilter.IsAllowed("read_file") || decodedFilter.IsAllowed("delete_all"))
        {
            throw new InvalidOperationException("NatsMcpStreamChunkHeaders filter round-trip failed.");
        }

        WorkerMicroStats stats = new()
        {
            ActiveSlots = 2,
            OwnedSessions = 3,
            Draining = false,
            OpenCircuits = 0,
            Os = "linux",
            Providers = ["claude"],
            Toolchains = ["dotnet-10"],
        };
        WorkerMicroStats roundTrippedStats = WorkerMicroStats.FromJsonNode(stats.ToJsonObject());
        if (roundTrippedStats.ActiveSlots != 2 || !string.Equals(roundTrippedStats.Os, "linux", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("WorkerMicroStats JsonNode round-trip failed.");
        }

        await VerifyM11NatsWireConstructionAsync(subjects, stats).ConfigureAwait(false);
    }

    private static async Task VerifyM11NatsWireConstructionAsync(SubjectRegistry subjects, WorkerMicroStats stats)
    {
        NatsOpts natsOpts = NatsOpts.Default with
        {
            Url = "nats://127.0.0.1:4222",
            SerializerRegistry = new NatsJsonContextSerializerRegistry(NatsJsonContext.Default, AgentSdkJsonContext.Default),
        };
        NatsConnection connection = new(natsOpts);
        await using (connection.ConfigureAwait(false))
        {
            NatsMcpGatewayTunnel tunnel = new(connection, subjects, "gw-1");
            using HttpClient httpClient = new(McpGateway.CreateSafeHttpHandler(), disposeHandler: true);
            _ = new McpGateway(httpClient, credentialResolver: null, new McpGatewayOptions(), tunnel);

            NatsMcpTunnelResponder responder = new(
                connection,
                subjects,
                "gw-1",
                new Dictionary<string, McpGatewayUpstream>(StringComparer.Ordinal));
            await using (responder.ConfigureAwait(false))
            {
                NatsWorkerMicroService micro = new(connection, new WorkerId("w-aot"), "1.0.0", () => stats);
                await using (micro.ConfigureAwait(false))
                {
                    if (!string.Equals(micro.EndpointSubject, "agentsdk.worker.w-aot", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Unexpected micro endpoint subject: {micro.EndpointSubject}");
                    }
                }
            }
        }
    }

    public static void VerifyM12AotSmoke(DateTimeOffset timestamp)
    {
        ReadOnlySpan<byte> payload = "{\"approve\":true}"u8;
        UndoWindowRecord undo = new()
        {
            ScheduleId = "undo-aot-1",
            TargetSubject = "aot.ev.undo",
            PayloadSha256 = UndoWindowRecord.ComputeSha256Hex(payload),
            ReleaseAtUtc = timestamp.AddMinutes(5),
        };
        string undoJson = JsonSerializer.Serialize(undo, NatsJsonContext.Default.UndoWindowRecord);
        UndoWindowRecord? rtUndo = JsonSerializer.Deserialize(undoJson, NatsJsonContext.Default.UndoWindowRecord);
        if (rtUndo is null || !rtUndo.VerifyExactBytes(payload))
        {
            throw new InvalidOperationException("UndoWindowRecord AOT round-trip or SHA-256 verification failed.");
        }

        TopologyHealthReport report = TopologyHealthReport.Healthy("AOT_CAP_VERSIONS", checkedSources: 1, maxObservedLag: 0);
        string reportJson = JsonSerializer.Serialize(report, NatsJsonContext.Default.TopologyHealthReport);
        TopologyHealthReport? rtReport = JsonSerializer.Deserialize(reportJson, NatsJsonContext.Default.TopologyHealthReport);
        if (rtReport is null || !rtReport.IsHealthy)
        {
            throw new InvalidOperationException("TopologyHealthReport AOT round-trip failed.");
        }

        AuthCalloutRequestClaims req = new()
        {
            JwtId = "jti-aot",
            AuthorizationRequest = new AuthCalloutRequestClaims.AuthCalloutRequestBody
            {
                Type = "authorization_request",
                Version = 2,
                ConnectOptions = new AuthCalloutConnectOptions { Username = "worker-aot", Lang = "dotnet" },
            },
        };
        string reqJson = JsonSerializer.Serialize(req, NatsJsonContext.Default.AuthCalloutRequestClaims);
        AuthCalloutRequestClaims? rtReq = JsonSerializer.Deserialize(reqJson, NatsJsonContext.Default.AuthCalloutRequestClaims);
        if (rtReq?.AuthorizationRequest?.ConnectOptions?.Username is not "worker-aot")
        {
            throw new InvalidOperationException("AuthCalloutRequestClaims AOT round-trip failed.");
        }

        AuthCalloutUserClaims user = new()
        {
            JwtId = "user-aot",
            User = new AuthCalloutUserClaims.AuthCalloutUserBody
            {
                Type = "user",
                Version = 2,
                Pub = new AuthCalloutUserClaims.AuthCalloutPermissionRules { Allow = ["aot.ev.>"] },
            },
        };
        string userJson = JsonSerializer.Serialize(user, NatsJsonContext.Default.AuthCalloutUserClaims);
        AuthCalloutUserClaims? rtUser = JsonSerializer.Deserialize(userJson, NatsJsonContext.Default.AuthCalloutUserClaims);
        if (rtUser?.User?.Pub?.Allow is null || rtUser.User.Pub.Allow.Count != 1)
        {
            throw new InvalidOperationException("AuthCalloutUserClaims AOT round-trip failed.");
        }
    }

    public static void VerifyPreview4NatsAotSmoke(DateTimeOffset timestamp)
    {
        SubjectRegistry subjects = new("aot-pref");
        string strictSubject = subjects.WorkQueueStrictHostSubject(new WorkerId("mac-01"), WorkPriorityLane.P1InFlightAndWarmForks);
        if (!strictSubject.EndsWith(".p1_strict", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected strict-host subject: {strictSubject}");
        }

        NatsRunStepOwnershipRecord ownership = new()
        {
            RunId = "aot-run",
            NodeId = "sign",
            SessionId = "aot-s1",
            OwnerWorkerId = "mac-01",
            WorkerEpoch = 2,
            UpdatedAtUtc = timestamp,
        };
        NatsRunStepOwnershipRecord? rtOwnership = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(ownership, NatsJsonContext.Default.NatsRunStepOwnershipRecord),
            NatsJsonContext.Default.NatsRunStepOwnershipRecord);
        if (rtOwnership is null || rtOwnership.OwnerWorkerId is not "mac-01" || rtOwnership.WorkerEpoch != 2)
        {
            throw new InvalidOperationException("NatsRunStepOwnershipRecord JSON round-trip failed.");
        }

        WorkItem strictItem = new()
        {
            Id = "aot-strict-1",
            IdempotencyKey = "aot-strict-idem-1",
            RootRunId = new RunId("aot-run"),
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            RoutingMode = RoutingMode.StrictHost,
            PreferredWorkerId = new WorkerId("mac-01"),
            PayloadType = "fx.evaluate_gate",
            PayloadJson = "{}",
        };
        NatsWorkItemEnvelope env = new(strictItem, strictSubject, IsHostAffinity: true, OriginalPreferredWorkerId: "mac-01", timestamp);
        NatsWorkItemEnvelope? rtEnv = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(env, NatsJsonContext.Default.NatsWorkItemEnvelope),
            NatsJsonContext.Default.NatsWorkItemEnvelope);
        if (rtEnv?.Item.RoutingMode != RoutingMode.StrictHost || rtEnv.Item.PreferredWorkerId?.Value is not "mac-01")
        {
            throw new InvalidOperationException("StrictHost NatsWorkItemEnvelope JSON round-trip failed.");
        }

        NatsRunCoordinatorOptions opts = new()
        {
            WorkItemEnricher = static (item, _, _) => ValueTask.FromResult(item),
        };
        if (opts.WorkItemEnricher is null)
        {
            throw new InvalidOperationException("NatsRunCoordinatorOptions.WorkItemEnricher was null.");
        }
    }
}
