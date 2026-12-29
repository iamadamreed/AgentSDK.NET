using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.BehaviorTree;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Mcp;
using AgentSdk.Session;
using AgentSdk.StageGates;
using AgentSdk.WorkQueue.Payloads;

namespace AgentSdk.AotSmoke;

internal static class CoreSmokeScenarios
{
    public static void VerifyJsonRoundTrip(SessionId sessionId, DateTimeOffset timestamp)
    {
        AgentEvent original = new TurnEvent
        {
            SessionId = sessionId,
            Sequence = 2,
            JournalEpoch = "j1",
            WorkerEpoch = 1,
            AgentEpoch = 1,
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-aot-roundtrip",
            TurnId = "turn-1",
            IsCompleted = true,
            Outcome = TurnOutcome.Success,
            StopReason = "end_turn",
            DurationMs = 42,
        };

        string json = JsonSerializer.Serialize(original, AgentSdkJsonContext.Default.AgentEvent);
        AgentEvent? deserialized = JsonSerializer.Deserialize(json, AgentSdkJsonContext.Default.AgentEvent);

        if (deserialized is not TurnEvent roundTripped
            || !string.Equals(roundTripped.TurnId, "turn-1", StringComparison.Ordinal)
            || roundTripped.Outcome != TurnOutcome.Success
            || roundTripped.Sequence != 2)
        {
            throw new InvalidOperationException("Polymorphic TurnEvent JSON round-trip failed.");
        }
    }

    public static void VerifySessionFold(SessionId sessionId, DateTimeOffset timestamp)
    {
        SessionSnapshot initial = new()
        {
            SessionId = sessionId,
            Provider = AgentProviderId.Claude,
            UpdatedAtUtc = timestamp,
        };

        AgentEvent[] events =
        [
            new TurnEvent
            {
                SessionId = sessionId,
                Sequence = 1,
                JournalEpoch = "j1",
                SourceTimestampUtc = timestamp,
                PublishedAtUtc = timestamp,
                EventId = "evt-turn-start",
                TurnId = "turn-1",
                IsCompleted = false,
            },
            new TurnEvent
            {
                SessionId = sessionId,
                Sequence = 2,
                JournalEpoch = "j1",
                SourceTimestampUtc = timestamp.AddSeconds(1),
                PublishedAtUtc = timestamp.AddSeconds(1),
                EventId = "evt-turn-end",
                TurnId = "turn-1",
                IsCompleted = true,
                Outcome = TurnOutcome.Success,
                StopReason = "end_turn",
            },
        ];

        SessionSnapshot folded = SessionFold.Replay(initial, events);
        if (folded.CompletedTurns != 1 || folded.LastSequence != 2 || folded.State != SessionState.WarmIdle)
        {
            throw new InvalidOperationException("SessionFold.Replay produced an unexpected snapshot.");
        }
    }

    public static void VerifyToolPolicyCompiler()
    {
        ToolPolicyCompiler compiler = new();
        ToolPolicySpec spec = new()
        {
            Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch],
            ReadOnlyWorkspace = true,
        };

        CompiledLaunchToolPolicy compiled = compiler.Compile(AgentProviderId.Claude, spec);
        if (compiled.AllowedTools.Count == 0 || compiled.DisallowedTools.Count == 0 || !compiled.ReadOnlyWorkspace)
        {
            throw new InvalidOperationException("ToolPolicyCompiler.Compile produced an unexpected policy.");
        }
    }

    public static void VerifyBehaviorTree()
    {
        BehaviorTreeDefinition flow = SoftwareFactoryFlows.CreateIssueToPrFlow();
        BehaviorTreeEngine engine = new();

        BehaviorValidationReport report = BehaviorTreeValidator.Validate(flow);
        if (!report.IsValid || report.MaxTickStepBound <= 0)
        {
            throw new InvalidOperationException("BehaviorTreeValidator.Validate reported problems.");
        }

        string serialized = BehaviorJsonSerializer.Serialize(flow);
        BehaviorTreeDefinition roundTripped = BehaviorJsonSerializer.DeserializeDefinition(serialized);
        if (!string.Equals(roundTripped.Id, flow.Id, StringComparison.Ordinal)
            || !string.Equals(roundTripped.Version, flow.Version, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("BehaviorJsonSerializer definition round-trip failed.");
        }

        (BehaviorState initial, _) = engine.Start(flow, initialBudgetUsd: 10.0m);
        BehaviorStepResult<BehaviorState> step = engine.Step(flow, initial, new BehaviorInput("triage.ready"));
        if (step.WasRejected)
        {
            throw new InvalidOperationException($"BehaviorTreeEngine.Step rejected cue: {step.RejectionReason}");
        }

        (AotSmokeGeneratedFlow.GeneratedState genState, IReadOnlyList<BehaviorEffect> genStartEffects) =
            AotSmokeGeneratedFlow.StartStruct(initialBudgetUsd: 10.0m);
        if (genStartEffects.Count == 0 || genState.IsTerminal)
        {
            throw new InvalidOperationException("AotSmokeGeneratedFlow.StartStruct produced an unexpected initial state.");
        }

        BehaviorStepResult<AotSmokeGeneratedFlow.GeneratedState> genStep1 =
            AotSmokeGeneratedFlow.StepStruct(in genState, AotSmokeGeneratedFlow.CueId.TriageReady);
        if (genStep1.WasRejected)
        {
            throw new InvalidOperationException($"AotSmokeGeneratedFlow.StepStruct rejected triage.ready: {genStep1.RejectionReason}");
        }

        AotSmokeGeneratedFlow.GeneratedState afterTriage = genStep1.NextState;
        BehaviorStepResult<AotSmokeGeneratedFlow.GeneratedState> genStep2 =
            AotSmokeGeneratedFlow.StepStruct(in afterTriage, AotSmokeGeneratedFlow.CueId.VerifyPass);
        if (genStep2.WasRejected || !genStep2.NextState.IsTerminal)
        {
            throw new InvalidOperationException("AotSmokeGeneratedFlow.StepStruct did not complete on verify.pass.");
        }
    }

    public static async Task VerifyDiffRatchetStageGateAsync()
    {
        DiffRatchetStageGate gate = new(protectedPaths: ["Directory.Build.props"]);
        StageGateContext context = new()
        {
            WorkingDirectory = "workspace",
            ChangedPaths = ["src/Example.cs"],
            CandidateDiffText = "+// clean change\n",
        };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        if (verdict.Status != GateStatus.Passed)
        {
            throw new InvalidOperationException($"DiffRatchetStageGate returned unexpected status: {verdict.Status}");
        }
    }

    public static void VerifyCustomIdAndSerializerBufferWriter(SessionId sessionId, DateTimeOffset timestamp)
    {
        AotSmokeCustomId id = new("custom-id-1");
        string utf8Formatted = FormatToUtf8(id);
        if (!string.Equals(utf8Formatted, "custom-id-1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"AotSmokeCustomId IUtf8SpanFormattable formatted '{utf8Formatted}'.");
        }

        string bareJson = JsonSerializer.Serialize(id, AotSmokeJsonContext.Default.AotSmokeCustomId);
        if (!string.Equals(bareJson, "\"custom-id-1\"", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"AotSmokeCustomId must serialize as bare JSON string, got: {bareJson}");
        }

        AotSmokeCustomId roundTripped = JsonSerializer.Deserialize(bareJson, AotSmokeJsonContext.Default.AotSmokeCustomId);
        if (roundTripped != id)
        {
            throw new InvalidOperationException("AotSmokeCustomId bare-string JSON round-trip failed.");
        }

        AssertLegacyObjectIdRejected("{\"value\":\"custom-id-1\"}");

        Dictionary<AotSmokeCustomId, string> map = new() { [id] = "ok" };
        string mapJson = JsonSerializer.Serialize(map, AotSmokeJsonContext.Default.DictionaryAotSmokeCustomIdString);
        Dictionary<AotSmokeCustomId, string>? rtMap =
            JsonSerializer.Deserialize(mapJson, AotSmokeJsonContext.Default.DictionaryAotSmokeCustomIdString);
        if (rtMap is null || !rtMap.TryGetValue(id, out string? mapVal) || !string.Equals(mapVal, "ok", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("AotSmokeCustomId dictionary key JSON round-trip failed.");
        }

        VerifySerializerBufferWriter(sessionId, timestamp);
    }

    public static async Task VerifyMcpToolPackAndHeaderScannerAsync(SessionId sessionId)
    {
        string canonicalSchema = DeterministicSchemaWriter.CanonicalizeJson(AotSmokeMcpToolPack.EchoCountInputSchemaJson);
        if (!string.Equals(AotSmokeMcpToolPack.EchoCountInputSchemaJson, canonicalSchema, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("AotSmokeMcpToolPack.EchoCountInputSchemaJson is not canonically sorted.");
        }

        IReadOnlyList<ICustomMcpTool> tools = AotSmokeMcpToolPack.CreateCustomTools();
        ICustomMcpTool echoTool = tools[0];
        McpToolCallResult result = await echoTool.ExecuteAsync(sessionId, "{\"count\":3,\"text\":\"hi\"}").ConfigureAwait(false);
        if (result.IsError || !string.Equals(result.Content, "3:hi hi hi", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Generated echo_count tool returned unexpected result: {result.Content}");
        }

        ReadOnlySpan<byte> rpcPayload =
            """{"jsonrpc":"2.0","params":{"name":"echo_count","arguments":{"count":2,"text":"hi"}},"id":7,"method":"tools/call"}"""u8;
        ParsedMcpRpcRequest parsed = McpJsonRpcHeaderScanner.ParseRequest(rpcPayload);
        if (!string.Equals(parsed.Method, "tools/call", StringComparison.Ordinal)
            || !string.Equals(parsed.ToolName, "echo_count", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("McpJsonRpcHeaderScanner.ParseRequest failed when params preceded method.");
        }
    }

    public static void VerifyGuardedBehaviorTree()
    {
        (AotSmokeGuardedFlow.GeneratedState initial, _) = AotSmokeGuardedFlow.StartStruct(initialBudgetUsd: 5.0m);
        BehaviorStepResult<AotSmokeGuardedFlow.GeneratedState> afterPlan =
            AotSmokeGuardedFlow.StepStruct(in initial, new BehaviorInput("plan.ready"));
        if (afterPlan.WasRejected)
        {
            throw new InvalidOperationException($"AotSmokeGuardedFlow rejected plan.ready: {afterPlan.RejectionReason}");
        }

        AotSmokeGuardedFlow.GeneratedState waiting = afterPlan.NextState;
        BehaviorStepResult<AotSmokeGuardedFlow.GeneratedState> denied =
            AotSmokeGuardedFlow.StepStruct(in waiting, new BehaviorInput("plan.approve", Confidence: 0.5));
        if (!denied.WasRejected)
        {
            throw new InvalidOperationException("AotSmokeGuardedFlow should have rejected confidence below 0.75.");
        }

        BehaviorStepResult<AotSmokeGuardedFlow.GeneratedState> approved =
            AotSmokeGuardedFlow.StepStruct(in waiting, new BehaviorInput("plan.approve", Confidence: 0.9));
        if (approved.WasRejected || !approved.NextState.IsTerminal)
        {
            throw new InvalidOperationException("AotSmokeGuardedFlow did not complete on valid guarded approval.");
        }
    }

    public static void VerifyWorkItemPayloadRoundTrip()
    {
        SpawnAgentWorkPayload payload = new(
            RunId: "aot-run-1",
            Sequence: 1,
            EffectIndex: 0,
            AgentSlug: "dotnet-expert",
            NodeId: "node-1",
            PromptTemplate: "Implement feature",
            SessionMode: "spawn");
        string json = WorkItemPayloadSerializer.Serialize(payload);
        SpawnAgentWorkPayload roundTripped = WorkItemPayloadSerializer.DeserializeSpawnAgent(json);
        if (!string.Equals(roundTripped.AgentSlug, "dotnet-expert", StringComparison.Ordinal)
            || !string.Equals(roundTripped.NodeId, "node-1", StringComparison.Ordinal)
            || roundTripped.Sequence != 1)
        {
            throw new InvalidOperationException("WorkItemPayloadSerializer round-trip failed for SpawnAgentWorkPayload.");
        }
    }

    public static void VerifyPreview3And4CoreAotSmoke(SessionId sessionId, DateTimeOffset timestamp)
    {
        VerifyBackgroundTasksAndAutonomousTurnAot(sessionId, timestamp);
        VerifyNodePlacementAndCancelPayloadAot();
    }

    private static void VerifyBackgroundTasksAndAutonomousTurnAot(SessionId sessionId, DateTimeOffset timestamp)
    {
        AgentEvent bgEvent = new BackgroundTasksChangedEvent
        {
            SessionId = sessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-aot-bg",
            ActiveTasks = [new BackgroundTaskInfo { TaskId = "bg-1", Status = BackgroundTaskStatus.Running, Description = "build" }],
        };
        AgentEvent? rtBg = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(bgEvent, AgentSdkJsonContext.Default.AgentEvent),
            AgentSdkJsonContext.Default.AgentEvent);
        if (rtBg is not BackgroundTasksChangedEvent parsedBg || parsedBg.ActiveTasks.Count != 1)
        {
            throw new InvalidOperationException("BackgroundTasksChangedEvent JSON round-trip failed.");
        }

        AgentEvent autoTurn = new TurnEvent
        {
            SessionId = sessionId,
            Sequence = 2,
            JournalEpoch = "j1",
            SourceTimestampUtc = timestamp.AddSeconds(1),
            PublishedAtUtc = timestamp.AddSeconds(1),
            EventId = "evt-aot-auto",
            TurnId = "auto-1",
            IsCompleted = true,
            Origin = TurnOrigin.Autonomous,
            Outcome = TurnOutcome.Success,
        };
        SessionSnapshot folded = SessionFold.Replay(
            new SessionSnapshot { SessionId = sessionId, Provider = AgentProviderId.Claude, State = SessionState.WarmIdle, UpdatedAtUtc = timestamp },
            [parsedBg, autoTurn]);
        if (folded.ActiveBackgroundTasks.Count != 1 || folded.CompletedAutonomousTurns != 1 || folded.CompletedTurns != 0)
        {
            throw new InvalidOperationException(
                $"SessionFold mismatch: bg={folded.ActiveBackgroundTasks.Count}, auto={folded.CompletedAutonomousTurns}, user={folded.CompletedTurns}, state={folded.State}, seq={folded.LastSequence}.");
        }
    }

    private static void VerifyNodePlacementAndCancelPayloadAot()
    {
        BehaviorTreeDefinition flow = Bt.Tree(
            "aot-placement",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent("builder", id: "build", doneCue: "b.ok", placement: new NodePlacementSpec
                    {
                        TargetWorkerId = new WorkerId("mac-studio-01"),
                        StrictTarget = true,
                        RequiredHostCapabilities = ["xcode"],
                    }),
                    Bt.Gate("sign", id: "sign", passCue: "s.ok", placement: new NodePlacementSpec
                    {
                        TargetWorkerId = new WorkerId("mac-studio-01"),
                        StrictTarget = true,
                    }),
                ]));
        if (!BehaviorTreeValidator.Validate(flow).IsValid)
        {
            throw new InvalidOperationException("Placement flow failed BehaviorTreeValidator.");
        }

        BehaviorTreeDefinition rtFlow = BehaviorJsonSerializer.DeserializeDefinition(BehaviorJsonSerializer.Serialize(flow));
        BehaviorTreeEngine engine = new();
        (BehaviorState s0, IReadOnlyList<BehaviorEffect> startFx) = engine.Start(rtFlow);
        BehaviorStepResult<BehaviorState> s1 = engine.Step(rtFlow, s0, new BehaviorInput("b.ok"));
        if (startFx.OfType<SpawnAgentEffect>().FirstOrDefault()?.Placement?.StrictTarget != true
            || s1.Effects.OfType<EvaluateGateEffect>().FirstOrDefault()?.Placement?.TargetWorkerId?.Value is not "mac-studio-01")
        {
            throw new InvalidOperationException("NodePlacementSpec did not propagate through BehaviorJsonSerializer/BehaviorTreeEngine.");
        }

        CancelAgentWorkPayload cancel = new("aot-run", 3, 1, "build", "cancelled", SessionId: "aot-s1", OwnerWorkerId: "mac-studio-01");
        CancelAgentWorkPayload rtCancel = WorkItemPayloadSerializer.DeserializeCancelAgent(WorkItemPayloadSerializer.Serialize(cancel));
        if (rtCancel.SessionId is not "aot-s1" || rtCancel.OwnerWorkerId is not "mac-studio-01")
        {
            throw new InvalidOperationException("CancelAgentWorkPayload ownership metadata round-trip failed.");
        }
    }

    private static string FormatToUtf8<T>(T value)
        where T : IUtf8SpanFormattable
    {
        Span<byte> buf = stackalloc byte[64];
        if (!value.TryFormat(buf, out int written, default, provider: null))
        {
            throw new InvalidOperationException($"IUtf8SpanFormattable.TryFormat failed for {typeof(T).Name}.");
        }

        return Encoding.UTF8.GetString(buf[..written]);
    }

    private static void AssertLegacyObjectIdRejected(string legacyJson)
    {
        bool rejected = false;
        try
        {
            _ = JsonSerializer.Deserialize(legacyJson, AotSmokeJsonContext.Default.AotSmokeCustomId);
        }
        catch (JsonException)
        {
            rejected = true;
        }

        if (!rejected)
        {
            throw new InvalidOperationException("AotSmokeCustomId must reject legacy object-wrapped JSON payloads.");
        }
    }

    private static void VerifySerializerBufferWriter(SessionId sessionId, DateTimeOffset timestamp)
    {
        SystemTextJsonAgentSerializer serializer = new();
        ArrayBufferWriter<byte> buffer = new(256);
        AgentEvent turn = new TurnEvent
        {
            SessionId = sessionId,
            Sequence = 10,
            JournalEpoch = "j1",
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-bufwriter",
            TurnId = "turn-bw",
            IsCompleted = true,
            Outcome = TurnOutcome.Success,
        };

        serializer.Serialize(turn, buffer);
        AgentEvent roundTripped = serializer.Deserialize<AgentEvent>(buffer.WrittenSpan);
        if (roundTripped is not TurnEvent rtTurn || !string.Equals(rtTurn.TurnId, "turn-bw", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SystemTextJsonAgentSerializer buffer-writer round-trip failed.");
        }
    }
}
