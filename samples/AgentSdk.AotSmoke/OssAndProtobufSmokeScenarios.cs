using System.Net.ServerSentEvents;
using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Serialization.Protobuf;
using AgentSdk.Serialization.Protobuf.Effects;
using AgentSdk.Session.Storage;
using AgentSdk.StageGates;

namespace AgentSdk.AotSmoke;

internal static class OssAndProtobufSmokeScenarios
{
    public static async Task VerifyM8OssAdoptionsAsync()
    {
        await VerifyM8ArtifactSchemaAsync().ConfigureAwait(false);
        VerifyM8CapabilitiesOss();
        await VerifyM8SseParserAsync().ConfigureAwait(false);
    }

    private static async Task VerifyM8ArtifactSchemaAsync()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": { "tag": { "type": "string", "pattern": "^[a-z]+$" } },
              "type": "object",
              "additionalProperties": false,
              "required": ["name"],
              "properties": { "name": { "$ref": "#/$defs/tag" } }
            }
            """;

        InMemoryArtifactStore store = new();
        await store.WriteAsync("aot-m8", "ok.json", "application/json", """{"name":"valid"}""").ConfigureAwait(false);
        await store.WriteAsync("aot-m8", "bad.json", "application/json", """{"name":"BAD","extra":1}""").ConfigureAwait(false);

        ArtifactSchemaStageGate okGate = new("ok", [new ArtifactSchemaRule { ArtifactName = "ok.json", JsonSchema = schema }]);
        GateVerdict okVerdict = await okGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "w", ArtifactStore = store, ArtifactScope = "aot-m8" }).ConfigureAwait(false);
        if (okVerdict.Status != GateStatus.Passed)
        {
            throw new InvalidOperationException($"Corvus Draft 2020-12 valid payload failed: {okVerdict.Summary}");
        }

        ArtifactSchemaStageGate badGate = new("bad", [new ArtifactSchemaRule { ArtifactName = "bad.json", JsonSchema = schema }]);
        GateVerdict badVerdict = await badGate.EvaluateAsync(new StageGateContext { WorkingDirectory = "w", ArtifactStore = store, ArtifactScope = "aot-m8" }).ConfigureAwait(false);
        if (badVerdict.Status == GateStatus.Passed)
        {
            throw new InvalidOperationException("Corvus Draft 2020-12 invalid payload unexpectedly passed.");
        }
    }

    private static void VerifyM8CapabilitiesOss()
    {
        const string md = """
            ---
            name: aot-agent
            description: "AOT YAML check"
            skills: "alpha,beta"
            ---
            System body.
            """;
        AgentPackage pkg = ClaudeMarkdownImporter.ImportAgentMarkdown(md, "aot-agent");
        if (pkg.Skills.Count != 1 || !string.Equals(pkg.Skills[0], "alpha,beta", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("VYaml quoted-comma preservation failed.");
        }

        if (!SemVerRangeMatcher.IsMatch("10.0.100", "^10.0.0 || ^11.0.0") || SemVerRangeMatcher.IsMatch("9.0.0", "^10.0.0 || ^11.0.0"))
        {
            throw new InvalidOperationException("Semver v3 range check failed.");
        }

        if (!PathGlobMatcher.IsMatch(".git/config", ".git/**") || PathGlobMatcher.IsMatch("src/app.cs", ".git/**"))
        {
            throw new InvalidOperationException("PathGlobMatcher FileSystemGlobbing check failed.");
        }
    }

    private static async Task VerifyM8SseParserAsync()
    {
        const string sse = ": keepalive\nevent: endpoint\ndata: /messages\n\ndata: {\"ok\":true}\n\n";
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(sse));
        List<SseItem<string>> items = [];
        await foreach (SseItem<string> item in SseParser.Create(stream).EnumerateAsync().ConfigureAwait(false))
        {
            items.Add(item);
        }

        if (items.Count != 2 || !string.Equals(items[0].EventType, "endpoint", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BCL SseParser round-trip failed.");
        }
    }

    public static void VerifyM9ProtobufAotSmoke(DateTimeOffset timestamp)
    {
        VerifyM9TurnEvent(timestamp);
        VerifyM9ContentDeltaEvent(timestamp);
        VerifyM9UsageEvent(timestamp);
        VerifyM9ProtobufSnapshot(timestamp);
        VerifyM9EffectEnvelope(timestamp);
        VerifyM9EffectResult(timestamp);
        VerifyM9BackgroundTaskAndStrictHostProtobuf(timestamp);
    }

    private static void VerifyM9TurnEvent(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        AgentEvent turnEvent = new TurnEvent
        {
            SessionId = new SessionId("aot-m9-session"),
            Sequence = 1,
            JournalEpoch = "j1",
            WorkerEpoch = 2,
            AgentEpoch = 3,
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-m9-turn",
            TurnId = "turn-m9-1",
            IsCompleted = true,
            Outcome = TurnOutcome.Success,
            StopReason = "end_turn",
            DurationMs = 95,
        };

        ReadOnlyMemory<byte> turnBytes = serializer.Serialize(turnEvent);
        AgentEvent rtTurnBase = serializer.Deserialize<AgentEvent>(turnBytes.Span);
        if (rtTurnBase is not TurnEvent rtTurn
            || !string.Equals(rtTurn.TurnId, "turn-m9-1", StringComparison.Ordinal)
            || rtTurn.Outcome != TurnOutcome.Success
            || rtTurn.Sequence != 1)
        {
            throw new InvalidOperationException("Protobuf polymorphic TurnEvent round-trip failed.");
        }
    }

    private static void VerifyM9ContentDeltaEvent(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        ContentDeltaEvent delta = new()
        {
            SessionId = new SessionId("aot-m9-session"),
            Sequence = 3,
            JournalEpoch = "j1",
            WorkerEpoch = 2,
            AgentEpoch = 3,
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-m9-delta",
            ItemId = "item-m9-1",
            ByteOffset = 64,
            DeltaText = "hello aot",
        };

        System.Buffers.ArrayBufferWriter<byte> writer = new();
        serializer.Serialize<AgentEvent>(delta, writer);
        AgentEvent rt = serializer.Deserialize<AgentEvent>(writer.WrittenSpan);
        if (rt is not ContentDeltaEvent rtDelta || !string.Equals(rtDelta.DeltaText, "hello aot", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Protobuf ContentDeltaEvent BufferWriter round-trip failed.");
        }
    }

    private static void VerifyM9UsageEvent(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        AgentEvent usageEvent = new UsageObservedEvent
        {
            SessionId = new SessionId("aot-m9-session"),
            Sequence = 2,
            JournalEpoch = "j1",
            WorkerEpoch = 2,
            AgentEpoch = 3,
            SourceTimestampUtc = timestamp.AddSeconds(1),
            PublishedAtUtc = timestamp.AddSeconds(1),
            EventId = "evt-m9-usage",
            TurnId = "turn-m9-1",
            Model = "claude-sonnet-4",
            InputTokens = 1200,
            OutputTokens = 300,
            CacheReadTokens = 800,
            EstimatedCostUsd = 0.01234m,
            IsTurnTotal = true,
        };

        ReadOnlyMemory<byte> usageBytes = serializer.Serialize(usageEvent);
        AgentEvent rtUsageBase = serializer.Deserialize<AgentEvent>(usageBytes.Span);
        if (rtUsageBase is not UsageObservedEvent rtUsage
            || rtUsage.EstimatedCostUsd != 0.01234m
            || !string.Equals(rtUsage.Model, "claude-sonnet-4", StringComparison.Ordinal)
            || rtUsage.CacheReadTokens != 800)
        {
            throw new InvalidOperationException("Protobuf polymorphic UsageObservedEvent round-trip failed.");
        }
    }

    private static void VerifyM9ProtobufSnapshot(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        SessionId sessionId = new("aot-m9-session");
        ProcessIdentity activeProcess = new(ProcessId: 9001, StartTimeUtcTicks: timestamp.UtcTicks, HolderProcessId: 9000);
        PendingInteraction interaction = new(
            "int-m9-1",
            "approval",
            "Approve deployment?",
            "{\"env\":\"staging\"}",
            [new InteractionOption("opt-yes", "Approve", "Proceed with rollout")],
            timestamp);

        SessionSnapshot snapshot = new()
        {
            SessionId = sessionId,
            Provider = AgentProviderId.Claude,
            RunId = new RunId("run-m9"),
            AccountId = new AccountId("acct-m9"),
            State = SessionState.WarmIdle,
            LastSequence = 5,
            CompletedTurns = 2,
            TotalSpentUsd = 0.01234m,
            PendingInteractions = new Dictionary<string, PendingInteraction>(StringComparer.Ordinal)
            {
                [interaction.InteractionId] = interaction,
            },
            AdmittedSendKeys = new HashSet<string>(StringComparer.Ordinal) { "send-key-m9-1" },
            ActiveProcess = activeProcess,
            UpdatedAtUtc = timestamp,
        };

        ReadOnlyMemory<byte> bytes = serializer.Serialize(snapshot);
        SessionSnapshot rt = serializer.Deserialize<SessionSnapshot>(bytes.Span);
        if (!string.Equals(rt.SessionId.Value, sessionId.Value, StringComparison.Ordinal)
            || rt.ActiveProcess != activeProcess
            || rt.TotalSpentUsd != 0.01234m
            || !rt.AdmittedSendKeys.Contains("send-key-m9-1")
            || !rt.PendingInteractions.TryGetValue("int-m9-1", out PendingInteraction? rtInteraction)
            || rtInteraction.Options.Count != 1
            || !string.Equals(rtInteraction.Options[0].Id, "opt-yes", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Protobuf SessionSnapshot round-trip failed.");
        }
    }

    private static void VerifyM9EffectEnvelope(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        EffectWireEnvelope envelope = new()
        {
            EffectId = "fx-m9-1",
            IdempotencyKey = "idem-m9-1",
            RootRunId = new RunId("run-m9"),
            PriorityLane = 1,
            RoutingMode = 2,
            PreferredWorkerId = new WorkerId("w-m9"),
            PreferredAccountId = new AccountId("acct-m9"),
            RequiredProvider = AgentProviderId.Claude,
            FallbackProviders = [AgentProviderId.Grok],
            PlacementTags = ["linux"],
            RequiredHostCapabilities = ["sandbox"],
            CacheWarmUntilUtc = timestamp.AddMinutes(5),
            Kind = EffectWireKind.SpawnAgent,
            SpawnAgent = new SpawnAgentWireEffect("dotnet-expert", "implement", "Fix issue"),
        };

        ReadOnlyMemory<byte> envBytes = serializer.Serialize(envelope);
        EffectWireEnvelope rtEnv = serializer.Deserialize<EffectWireEnvelope>(envBytes.Span);
        if (rtEnv.Kind != EffectWireKind.SpawnAgent
            || rtEnv.SpawnAgent is null
            || !string.Equals(rtEnv.SpawnAgent.AgentSlug, "dotnet-expert", StringComparison.Ordinal)
            || !string.Equals(rtEnv.SpawnAgent.PromptTemplate, "Fix issue", StringComparison.Ordinal)
            || !string.Equals(rtEnv.EffectId, "fx-m9-1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Protobuf EffectWireEnvelope round-trip failed.");
        }
    }

    private static void VerifyM9EffectResult(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        EffectWireResult result = new()
        {
            EffectId = "fx-m9-1",
            IdempotencyKey = "idem-m9-1",
            Succeeded = false,
            ErrorMessage = "Gate rejected change.",
            CompletedAtUtc = timestamp,
            Findings = [new GateFindingWireItem("diff-ratchet", "error", "Protected path modified", "Directory.Build.props", 12)],
        };

        ReadOnlyMemory<byte> resBytes = serializer.Serialize(result);
        EffectWireResult rtRes = serializer.Deserialize<EffectWireResult>(resBytes.Span);
        if (rtRes.Succeeded
            || !string.Equals(rtRes.ErrorMessage, "Gate rejected change.", StringComparison.Ordinal)
            || rtRes.Findings.Count != 1
            || !string.Equals(rtRes.Findings[0].Check, "diff-ratchet", StringComparison.Ordinal)
            || !string.Equals(rtRes.Findings[0].Path, "Directory.Build.props", StringComparison.Ordinal)
            || rtRes.Findings[0].Line != 12)
        {
            throw new InvalidOperationException("Protobuf EffectWireResult round-trip failed.");
        }
    }

    private static void VerifyM9BackgroundTaskAndStrictHostProtobuf(DateTimeOffset timestamp)
    {
        ProtobufAgentSerializer serializer = ProtobufAgentSerializer.Default;
        AgentEvent bgEvent = new BackgroundTasksChangedEvent
        {
            SessionId = new SessionId("aot-m9-bg"),
            Sequence = 1,
            JournalEpoch = "j1",
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-m9-bg",
            ActiveTasks = [new BackgroundTaskInfo { TaskId = "bg-m9", Status = BackgroundTaskStatus.Running, Kind = "shell" }],
        };
        AgentEvent rtBg = serializer.Deserialize<AgentEvent>(serializer.Serialize(bgEvent).Span);
        if (rtBg is not BackgroundTasksChangedEvent parsedBg || parsedBg.ActiveTasks.Count != 1)
        {
            throw new InvalidOperationException("Protobuf BackgroundTasksChangedEvent round-trip failed.");
        }

        EffectWireEnvelope strictEnv = new()
        {
            EffectId = "fx-m9-strict",
            IdempotencyKey = "idem-m9-strict",
            RootRunId = new RunId("run-m9"),
            PriorityLane = 1,
            RoutingMode = 3,
            PreferredWorkerId = new WorkerId("mac-studio-01"),
            Kind = EffectWireKind.EvaluateGate,
            EvaluateGate = new EvaluateGateWireEffect("sign-ios", "sign"),
        };
        EffectWireEnvelope rtStrict = serializer.Deserialize<EffectWireEnvelope>(serializer.Serialize(strictEnv).Span);
        if (rtStrict.RoutingMode != 3 || rtStrict.PreferredWorkerId?.Value is not "mac-studio-01")
        {
            throw new InvalidOperationException("Protobuf StrictHost EffectWireEnvelope round-trip failed.");
        }
    }
}
