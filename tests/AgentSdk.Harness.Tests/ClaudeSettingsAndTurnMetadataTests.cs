using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Claude;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class ClaudeSettingsAndTurnMetadataTests
{
    private static readonly DateTimeOffset s_baseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task StaticCapabilities_Advertise_Supported_Flags()
    {
        using TestSandbox sandbox = new();
        ClaudeHarnessDriver driver = new(sandbox.FakeExecutablePath, new FakeTimeProvider(s_baseTime));
        AgentCapabilities caps = driver.StaticCapabilities;

        await Assert.That(caps.SupportsMcpImageResults).IsTrue();
        await Assert.That(caps.SupportsFallbackModel).IsTrue();
    }

    [Test]
    public async Task ToolClassifier_Maps_ToolSearch_And_Skill_Via_PermissionCallback()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        List<ToolPermissionRequest> observed = [];
        IHarnessConnection conn = await OpenConnectionAsync(
            sandbox,
            time,
            (req, _) =>
            {
                observed.Add(req);
                return ValueTask.FromResult(new ToolPermissionDecision(true));
            }).ConfigureAwait(false);

        try
        {
            await FeedAsync(conn, 1, """{"type":"control_request","request_id":"r1","request":{"subtype":"can_use_tool","tool_name":"ToolSearch","input":{"query":"foo"}}}""", time).ConfigureAwait(false);
            await FeedAsync(conn, 2, """{"type":"control_request","request_id":"r2","request":{"subtype":"can_use_tool","tool_name":"Skill","input":{"skill":"review"}}}""", time).ConfigureAwait(false);

            await Assert.That(observed.Count).IsEqualTo(2);
            await Assert.That(observed[0].CanonicalKind).IsEqualTo(CanonicalToolKind.ToolDiscovery);
            await Assert.That(observed[1].CanonicalKind).IsEqualTo(CanonicalToolKind.SkillInvoke);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ClaudeSettingsBuilder_BuildJson_Serializes_Typed_Fields_And_Merges_AdditionalProperties()
    {
        ClaudeSettingsSpec spec = new()
        {
            Hooks = new Dictionary<string, IReadOnlyList<ClaudeHookRule>>(StringComparer.Ordinal)
            {
                ["PreToolUse"] = [new ClaudeHookRule("Bash", [new ClaudeHookCommand("/bin/pre", TimeoutSeconds: 15)])],
                ["Stop"] = [new ClaudeHookRule(null, [new ClaudeHookCommand("/bin/stop")])],
            },
            Permissions = new ClaudePermissionsSettings(
                BlockWritesOutsideWorkingDirectories: true,
                Allow: ["Read"],
                Deny: ["Bash(rm:*)"]),
            DisableSkillShellExecution = true,
            CleanupPeriodDays = 14,
            AdditionalPropertiesJson = """{"hooks":{"PreToolUse":[{"matcher":"Edit","hooks":[{"type":"command","command":"/bin/extra"}]}]},"crossSessionInbound":"disabled","customFlag":true}""",
        };

        string json = ClaudeSettingsBuilder.BuildJson(spec);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        await Assert.That(root.GetProperty("disableSkillShellExecution").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("crossSessionInbound").GetString()).IsEqualTo("disabled");
        await Assert.That(root.GetProperty("cleanupPeriodDays").GetInt32()).IsEqualTo(14);
        await Assert.That(root.GetProperty("customFlag").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("permissions").GetProperty("blockWritesOutsideWorkingDirectories").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("hooks").GetProperty("PreToolUse").GetArrayLength()).IsEqualTo(2);
        await Assert.That(root.GetProperty("hooks").GetProperty("Stop")[0].TryGetProperty("matcher", out _)).IsFalse();
        await Assert.That(root.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0].GetProperty("timeout").GetInt32()).IsEqualTo(15);
    }

    [Test]
    public async Task ClaudeSettingsBuilder_Validates_Commands_Timeouts_And_JsonObjects()
    {
        await Assert.That(ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec())).IsEqualTo("{}");

        await Assert.That(() => ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec
        {
            Hooks = new Dictionary<string, IReadOnlyList<ClaudeHookRule>>(StringComparer.Ordinal)
            {
                ["PreToolUse"] = [new ClaudeHookRule("*", [new ClaudeHookCommand("bad\ncommand")])],
            },
        })).Throws<ArgumentException>();

        await Assert.That(() => ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec
        {
            Hooks = new Dictionary<string, IReadOnlyList<ClaudeHookRule>>(StringComparer.Ordinal)
            {
                ["PreToolUse"] = [new ClaudeHookRule("*", [new ClaudeHookCommand("ok", TimeoutSeconds: 0)])],
            },
        })).Throws<ArgumentOutOfRangeException>();

        await Assert.That(() => ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec { CleanupPeriodDays = -1 }))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(() => ClaudeSettingsBuilder.MergeJson("[]", "{}")).Throws<ArgumentException>();
        await Assert.That(() => ClaudeSettingsBuilder.MergeJson("{}", "{bad")).Throws<ArgumentException>();
    }

    [Test]
    public async Task ClaudeSettingsBuilder_MergeJson_Merges_Hook_Arrays_And_Nested_Objects()
    {
        string baseJson = """{"hooks":{"PreToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"a"}]}],"Stop":[{"hooks":[{"type":"command","command":"s"}]}]},"permissions":{"blockWritesOutsideWorkingDirectories":true,"allow":["Read"]},"cleanupPeriodDays":7}""";
        string overrideJson = """{"hooks":{"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"b"}]}],"PostToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"p"}]}]},"permissions":{"deny":["Bash"]},"cleanupPeriodDays":30}""";

        string merged = ClaudeSettingsBuilder.MergeJson(baseJson, overrideJson);
        using JsonDocument doc = JsonDocument.Parse(merged);
        JsonElement root = doc.RootElement;

        await Assert.That(root.GetProperty("cleanupPeriodDays").GetInt32()).IsEqualTo(30);
        await Assert.That(root.GetProperty("permissions").GetProperty("blockWritesOutsideWorkingDirectories").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("permissions").GetProperty("allow")[0].GetString()).IsEqualTo("Read");
        await Assert.That(root.GetProperty("permissions").GetProperty("deny")[0].GetString()).IsEqualTo("Bash");
        await Assert.That(root.GetProperty("hooks").GetProperty("PreToolUse").GetArrayLength()).IsEqualTo(2);
        await Assert.That(root.GetProperty("hooks").GetProperty("Stop").GetArrayLength()).IsEqualTo(1);
        await Assert.That(root.GetProperty("hooks").GetProperty("PostToolUse").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task DriverOptions_Stages_Merged_Settings_And_Emits_Runtime_Flags()
    {
        using TestSandbox sandbox = new();
        ClaudeHarnessDriverOptions options = new()
        {
            ExecutablePath = sandbox.FakeExecutablePath,
            DefaultSettings = new ClaudeSettingsSpec { DisableSkillShellExecution = true },
            IncludeHookEvents = true,
            ForwardSubagentText = true,
        };
        ClaudeHarnessDriver driver = new(options, new FakeTimeProvider(s_baseTime));

        HarnessStartSpec spec = sandbox.CreateSpec() with
        {
            FallbackModel = "claude-fallback",
            MaxStepsPerTurn = 5,
            MaxBudgetUsd = 1.25m,
            DisableBuiltInTools = true,
            ProviderOptionsJson = """{"crossSessionInbound":"disabled"}""",
            McpServers =
            [
                new McpServerConfig
                {
                    Name = "eager",
                    Transport = McpTransportKind.StreamableHttp,
                    Endpoint = new Uri("https://example.invalid/mcp"),
                    AlwaysLoad = true,
                },
            ],
        };

        AgentLaunchPlan plan = driver.PlanLaunch(spec);
        string claudeDir = Path.GetFullPath(Path.Combine(spec.ConfigDirectory, "claude"));
        string settingsPath = Path.Combine(claudeDir, "settings.json");

        await Assert.That(HasFlagPair(plan.Arguments, "--setting-sources", "")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--settings", settingsPath)).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--fallback-model", "claude-fallback")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--max-turns", "5")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--max-budget-usd", "1.25")).IsTrue();
        await Assert.That(HasFlagPair(plan.Arguments, "--tools", string.Empty)).IsTrue();
        await Assert.That(plan.Arguments.Contains("--include-hook-events", StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Arguments.Contains("--forward-subagent-text", StringComparer.Ordinal)).IsTrue();

        using JsonDocument settingsDoc = JsonDocument.Parse(plan.PreLaunchFiles[settingsPath]);
        await Assert.That(settingsDoc.RootElement.GetProperty("disableSkillShellExecution").GetBoolean()).IsTrue();
        await Assert.That(settingsDoc.RootElement.GetProperty("crossSessionInbound").GetString()).IsEqualTo("disabled");

        using JsonDocument mcpDoc = JsonDocument.Parse(plan.PreLaunchFiles[Path.Combine(claudeDir, "mcp-config.json")]);
        await Assert.That(mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("eager").GetProperty("alwaysLoad").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Driver_DisableBuiltInTools_And_Invalid_Limits_Are_Handled()
    {
        using TestSandbox sandbox = new();
        ClaudeHarnessDriver driver = new(sandbox.FakeExecutablePath, new FakeTimeProvider(s_baseTime));

        AgentLaunchPlan defaultPlan = driver.PlanLaunch(sandbox.CreateSpec());
        await Assert.That(defaultPlan.Arguments.Contains("--tools", StringComparer.Ordinal)).IsFalse();
        await Assert.That(defaultPlan.Arguments.Contains("--settings", StringComparer.Ordinal)).IsFalse();

        AgentLaunchPlan disabledPlan = driver.PlanLaunch(sandbox.CreateSpec() with { DisableBuiltInTools = true });
        await Assert.That(HasFlagPair(disabledPlan.Arguments, "--tools", string.Empty)).IsTrue();
        await Assert.That(disabledPlan.Arguments.Contains("--settings", StringComparer.Ordinal)).IsFalse();

        await Assert.That(() => driver.PlanLaunch(sandbox.CreateSpec() with { MaxStepsPerTurn = 0 }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => driver.PlanLaunch(sandbox.CreateSpec() with { MaxBudgetUsd = 0m }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => driver.PlanLaunch(sandbox.CreateSpec() with { ProviderOptionsJson = "[1,2]" }))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task StreamEvents_Emit_BlockStart_Items_Delta_Kinds_And_ParentToolUseId()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("hi"), "k-1").ConfigureAwait(false);

            TranscriptItemEvent toolStart = (await FeedAsync(conn, 1, """{"type":"stream_event","parent_tool_use_id":"sub-1","event":{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tu-9","name":"Read"}}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(toolStart.ItemId).IsEqualTo("tool_call:tu-9");
            await Assert.That(toolStart.Kind).IsEqualTo("tool_call");
            await Assert.That(toolStart.IsCompleted).IsFalse();
            await Assert.That(toolStart.ToolCallId).IsEqualTo("tu-9");
            await Assert.That(toolStart.ToolName).IsEqualTo("Read");
            await Assert.That(toolStart.BlockIndex).IsEqualTo(0);
            await Assert.That(toolStart.ParentToolUseId).IsEqualTo("sub-1");

            ContentDeltaEvent inputDelta = (await FeedAsync(conn, 2, """{"type":"stream_event","parent_tool_use_id":"sub-1","event":{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"a\":1}"}}}""", time).ConfigureAwait(false)).OfType<ContentDeltaEvent>().Single();
            await Assert.That(inputDelta.Kind).IsEqualTo(ContentDeltaKind.ToolInputJson);
            await Assert.That(inputDelta.ParentToolUseId).IsEqualTo("sub-1");

            TranscriptItemEvent thinkStart = (await FeedAsync(conn, 3, """{"type":"stream_event","event":{"type":"content_block_start","index":1,"content_block":{"type":"thinking"}}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(thinkStart.Kind).IsEqualTo("thinking");
            await Assert.That(thinkStart.IsCompleted).IsFalse();
            await Assert.That(thinkStart.BlockIndex).IsEqualTo(1);

            ContentDeltaEvent thinkDelta = (await FeedAsync(conn, 4, """{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"thinking_delta","thinking":"hmm"}}}""", time).ConfigureAwait(false)).OfType<ContentDeltaEvent>().Single();
            await Assert.That(thinkDelta.Kind).IsEqualTo(ContentDeltaKind.Thinking);

            TranscriptItemEvent textStart = (await FeedAsync(conn, 5, """{"type":"stream_event","event":{"type":"content_block_start","index":2,"content_block":{"type":"text"}}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(textStart.Kind).IsEqualTo("assistant_text");
            await Assert.That(textStart.IsCompleted).IsFalse();

            ContentDeltaEvent textDelta = (await FeedAsync(conn, 6, """{"type":"stream_event","event":{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"hi"}}}""", time).ConfigureAwait(false)).OfType<ContentDeltaEvent>().Single();
            await Assert.That(textDelta.Kind).IsEqualTo(ContentDeltaKind.Text);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Assistant_User_And_HookSystemFrames_Propagate_ParentToolUseId_And_Notices()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);

        try
        {
            TranscriptItemEvent assistant = (await FeedAsync(conn, 1, """{"type":"assistant","parent_tool_use_id":"parent-1","message":{"id":"m1","content":[{"type":"text","text":"sub"}]}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(assistant.ParentToolUseId).IsEqualTo("parent-1");

            TranscriptItemEvent user = (await FeedAsync(conn, 2, """{"type":"user","parent_tool_use_id":"parent-1","message":{"content":[{"type":"tool_result","tool_use_id":"tc-1","content":"ok"}]}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(user.ParentToolUseId).IsEqualTo("parent-1");

            NoticeEvent started = (await FeedAsync(conn, 3, """{"type":"system","subtype":"hook_started","hook_id":"h1"}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
            await Assert.That(started.Level).IsEqualTo("info");
            await Assert.That(started.Code).IsEqualTo("claude.hook_started");
            await Assert.That(started.Message).IsEqualTo("Claude hook event: hook_started");
            await Assert.That(started.DataJson).Contains("\"hook_id\":\"h1\"", StringComparison.Ordinal);

            NoticeEvent response = (await FeedAsync(conn, 4, """{"type":"system","subtype":"hook_response","hook_id":"h1","exit_code":0}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
            await Assert.That(response.Code).IsEqualTo("claude.hook_response");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ResultFrame_Maps_Refusal_Outcome_And_Populates_TurnDiagnostics()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("test"), "r-1").ConfigureAwait(false);
            string frame = """{"type":"result","subtype":"success","is_error":false,"stop_reason":"refusal","duration_ms":250,"duration_api_ms":200,"num_turns":3,"result":"declined","errors":["e1","e2"],"terminal_reason":"safety","api_error_status":400,"api_error_type":"invalid_request_error","api_error_origin":"anthropic","api_error":"policy_block","safety_stops":2,"usage":{"input_tokens":5,"output_tokens":1}}""";

            TurnEvent turn = (await FeedAsync(conn, 1, frame, time).ConfigureAwait(false)).OfType<TurnEvent>().Single();
            await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Refusal);
            await Assert.That(turn.Errors).IsEquivalentTo(["e1", "e2"]);
            await Assert.That(turn.NumTurns).IsEqualTo(3);
            await Assert.That(turn.DurationApiMs).IsEqualTo(200L);
            await Assert.That(turn.Diagnostics).IsNotNull();
            TurnDiagnostics diag = turn.Diagnostics!;
            await Assert.That(diag.Summary).IsEqualTo("declined");
            await Assert.That(diag.HttpStatusCode).IsEqualTo(400);
            await Assert.That(diag.ErrorType).IsEqualTo("invalid_request_error");
            await Assert.That(diag.ErrorOrigin).IsEqualTo("anthropic");
            await Assert.That(diag.ErrorCode).IsEqualTo("policy_block");
            await Assert.That(diag.ProviderMetadata).IsNotNull();
            await Assert.That(diag.ProviderMetadata!["subtype"]).IsEqualTo("success");
            await Assert.That(diag.ProviderMetadata["terminal_reason"]).IsEqualTo("safety");
            await Assert.That(diag.ProviderMetadata["safety_stops"]).IsEqualTo("2");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ResultFrame_With_No_Diagnostic_Fields_Leaves_Diagnostics_Null()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("test"), "r-2").ConfigureAwait(false);
            string frame = """{"type":"result","is_error":false,"duration_ms":10,"usage":{"input_tokens":1,"output_tokens":1}}""";

            TurnEvent turn = (await FeedAsync(conn, 1, frame, time).ConfigureAwait(false)).OfType<TurnEvent>().Single();
            await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Success);
            await Assert.That(turn.Diagnostics).IsNull();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SettingsBuilder_Enforces_CleanupPeriodDays_Min_One_OnFailure_And_2MiB_Cap()
    {
        ClaudeSettingsSpec spec = new()
        {
            CleanupPeriodDays = 1,
            Hooks = new Dictionary<string, IReadOnlyList<ClaudeHookRule>>(StringComparer.Ordinal)
            {
                ["PreToolUse"] = [new ClaudeHookRule("Bash", [new ClaudeHookCommand("/usr/bin/gate", TimeoutSeconds: 10, OnFailure: "block")])],
            },
        };

        string json = ClaudeSettingsBuilder.BuildJson(spec);
        using JsonDocument doc = JsonDocument.Parse(json);
        await Assert.That(doc.RootElement.GetProperty("cleanupPeriodDays").GetInt32()).IsEqualTo(1);
        JsonElement hook = doc.RootElement.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0];
        await Assert.That(hook.GetProperty("onFailure").GetString()).IsEqualTo("block");

        await Assert.That(() => ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec { CleanupPeriodDays = 0 }))
            .Throws<ArgumentOutOfRangeException>();

        string oversized = "{\"pad\":\"" + new string('x', 2 * 1024 * 1024) + "\"}";
        await Assert.That(() => ClaudeSettingsBuilder.MergeJson("{}", oversized))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task SystemFrame_Emits_Notices_For_HookProgress_And_ModelRefusal_Subtypes()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);
        NoticeEvent progress = (await FeedAsync(conn, 1, """{"type":"system","subtype":"hook_progress","stdout":"working"}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
        await Assert.That(progress.Code).IsEqualTo("claude.hook_progress");
        await Assert.That(progress.Level).IsEqualTo("info");

        NoticeEvent fallback = (await FeedAsync(conn, 2, """{"type":"system","subtype":"model_refusal_fallback","original_model":"a","fallback_model":"b"}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
        await Assert.That(fallback.Code).IsEqualTo("claude.model_refusal_fallback");
        await Assert.That(fallback.Level).IsEqualTo("warning");

        NoticeEvent noFallback = (await FeedAsync(conn, 3, """{"type":"system","subtype":"model_refusal_no_fallback","original_model":"a"}""", time).ConfigureAwait(false)).OfType<NoticeEvent>().Single();
        await Assert.That(noFallback.Code).IsEqualTo("claude.model_refusal_no_fallback");
        await Assert.That(noFallback.Level).IsEqualTo("warning");
    }

    [Test]
    public async Task Subagent_Assistant_Frame_And_ModelUsage_Preserve_TopLevel_Model()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        ClaudeHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        IHarnessConnection conn = await driver.OpenConnectionAsync(
            sandbox.CreateSpec() with { Model = "claude-sonnet-4" },
            new RecordingLineWriter(),
            new DelegatePermissionCallback((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true)))).ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("hi"), "m-1").ConfigureAwait(false);
            await FeedAsync(conn, 1, """{"type":"assistant","parent_tool_use_id":"sub-1","message":{"id":"ms1","model":"claude-haiku-3","content":[{"type":"text","text":"sub"}]}}""", time).ConfigureAwait(false);

            IReadOnlyList<AgentEvent> resultEvents = await FeedAsync(
                conn,
                2,
                """{"type":"result","is_error":false,"duration_ms":50,"usage":{"input_tokens":10,"output_tokens":5},"modelUsage":{"claude-haiku-3":{"contextWindow":100000},"claude-sonnet-4":{"contextWindow":200000}}}""",
                time).ConfigureAwait(false);

            UsageObservedEvent usage = resultEvents.OfType<UsageObservedEvent>().Single();
            TurnEvent turn = resultEvents.OfType<TurnEvent>().Single();
            await Assert.That(usage.Model).IsEqualTo("claude-sonnet-4");
            await Assert.That(usage.ContextWindowTokens).IsEqualTo(200000UL);
            await Assert.That(turn.Model).IsEqualTo("claude-sonnet-4");
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ResultFrame_Differences_Cumulative_DurationApiMs_Across_Turns()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("one"), "d-1").ConfigureAwait(false);
            TurnEvent turn1 = (await FeedAsync(conn, 1, """{"type":"result","is_error":false,"duration_ms":1500,"duration_api_ms":1200,"usage":{"input_tokens":1,"output_tokens":1}}""", time).ConfigureAwait(false)).OfType<TurnEvent>().Single();

            await conn.SendPromptAsync(PromptInput.FromText("two"), "d-2").ConfigureAwait(false);
            TurnEvent turn2 = (await FeedAsync(conn, 2, """{"type":"result","is_error":false,"duration_ms":1000,"duration_api_ms":2000,"usage":{"input_tokens":2,"output_tokens":2}}""", time).ConfigureAwait(false)).OfType<TurnEvent>().Single();

            await Assert.That(turn1.DurationApiMs).IsEqualTo(1200L);
            await Assert.That(turn2.DurationApiMs).IsEqualTo(800L);
            await Assert.That(turn1.Model).IsNull();
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Driver_Suppresses_Matching_FallbackModel_And_Formats_AllowedBuiltInTools()
    {
        using TestSandbox sandbox = new();
        ClaudeHarnessDriver driver = new(sandbox.FakeExecutablePath, new FakeTimeProvider(s_baseTime));

        AgentLaunchPlan sameModelPlan = driver.PlanLaunch(sandbox.CreateSpec() with
        {
            Model = "claude-sonnet-4",
            FallbackModel = "claude-sonnet-4",
            AllowedBuiltInTools = ["Read", "Glob", "Grep", "Read"],
        });
        await Assert.That(sameModelPlan.Arguments.Contains("--fallback-model", StringComparer.Ordinal)).IsFalse();
        await Assert.That(HasFlagPair(sameModelPlan.Arguments, "--tools", "Glob,Grep,Read")).IsTrue();

        AgentLaunchPlan emptySubsetPlan = driver.PlanLaunch(sandbox.CreateSpec() with
        {
            AllowedBuiltInTools = [],
        });
        await Assert.That(HasFlagPair(emptySubsetPlan.Arguments, "--tools", string.Empty)).IsTrue();
    }

    [Test]
    public async Task StreamEvents_Emit_NonCompleted_Item_For_Other_Block_Types()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        IHarnessConnection conn = await OpenConnectionAsync(sandbox, time).ConfigureAwait(false);

        try
        {
            await conn.SendPromptAsync(PromptInput.FromText("hi"), "o-1").ConfigureAwait(false);

            TranscriptItemEvent serverTool = (await FeedAsync(conn, 1, """{"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","id":"srv-1","name":"web_search"}}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(serverTool.Kind).IsEqualTo("server_tool_use");
            await Assert.That(serverTool.IsCompleted).IsFalse();
            await Assert.That(serverTool.ToolCallId).IsEqualTo("srv-1");
            await Assert.That(serverTool.ToolName).IsEqualTo("web_search");
            await Assert.That(serverTool.BlockIndex).IsEqualTo(0);

            TranscriptItemEvent missingType = (await FeedAsync(conn, 2, """{"type":"stream_event","event":{"type":"content_block_start","index":1,"content_block":{}}}""", time).ConfigureAwait(false)).OfType<TranscriptItemEvent>().Single();
            await Assert.That(missingType.Kind).IsEqualTo("other");
            await Assert.That(missingType.IsCompleted).IsFalse();
            await Assert.That(missingType.BlockIndex).IsEqualTo(1);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ToolClassifier_Maps_Agent_And_Task_To_Subagent()
    {
        using TestSandbox sandbox = new();
        FakeTimeProvider time = new(s_baseTime);
        List<ToolPermissionRequest> observed = [];
        IHarnessConnection conn = await OpenConnectionAsync(
            sandbox,
            time,
            (req, _) =>
            {
                observed.Add(req);
                return ValueTask.FromResult(new ToolPermissionDecision(true));
            }).ConfigureAwait(false);

        try
        {
            await FeedAsync(conn, 1, """{"type":"control_request","request_id":"s1","request":{"subtype":"can_use_tool","tool_name":"Agent","input":{}}}""", time).ConfigureAwait(false);
            await FeedAsync(conn, 2, """{"type":"control_request","request_id":"s2","request":{"subtype":"can_use_tool","tool_name":"Task","input":{}}}""", time).ConfigureAwait(false);

            await Assert.That(observed.Count).IsEqualTo(2);
            await Assert.That(observed[0].CanonicalKind).IsEqualTo(CanonicalToolKind.Subagent);
            await Assert.That(observed[1].CanonicalKind).IsEqualTo(CanonicalToolKind.Subagent);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ClaudeSettingsBuilder_Validates_CrossSessionInbound_Values()
    {
        foreach (string valid in new[] { "accept", "hold", "refuse" })
        {
            string json = ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec { CrossSessionInbound = valid });
            using JsonDocument doc = JsonDocument.Parse(json);
            await Assert.That(doc.RootElement.GetProperty("crossSessionInbound").GetString()).IsEqualTo(valid);
        }

        await Assert.That(() => ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec { CrossSessionInbound = "Refuse" }))
            .Throws<ArgumentException>();
        await Assert.That(() => ClaudeSettingsBuilder.BuildJson(new ClaudeSettingsSpec { CrossSessionInbound = "disabled" }))
            .Throws<ArgumentException>();
    }

    private static async Task<IHarnessConnection> OpenConnectionAsync(
        TestSandbox sandbox,
        FakeTimeProvider time,
        Func<ToolPermissionRequest, CancellationToken, ValueTask<ToolPermissionDecision>>? callback = null)
    {
        ClaudeHarnessDriver driver = new(sandbox.FakeExecutablePath, time);
        return await driver.OpenConnectionAsync(
            sandbox.CreateSpec(),
            new RecordingLineWriter(),
            new DelegatePermissionCallback(callback ?? ((_, _) => ValueTask.FromResult(new ToolPermissionDecision(true))))).ConfigureAwait(false);
    }

    private static ValueTask<IReadOnlyList<AgentEvent>> FeedAsync(
        IHarnessConnection conn,
        ulong line,
        string json,
        FakeTimeProvider time) =>
        conn.OnLineAsync(line, Encoding.UTF8.GetBytes(json), time.GetUtcNow());

    private static bool HasFlagPair(IReadOnlyList<string> args, string flag, string value)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal)
                && string.Equals(args[i + 1], value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class RecordingLineWriter : ILineWriter
    {
        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> utf8Line, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class DelegatePermissionCallback(
        Func<ToolPermissionRequest, CancellationToken, ValueTask<ToolPermissionDecision>> handler)
        : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default) =>
            handler(request, ct);
    }

    private sealed class TestSandbox : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"agentsdk-claude-s2-{Guid.NewGuid():N}");
        public string FakeExecutablePath { get; }

        public TestSandbox()
        {
            Directory.CreateDirectory(Root);
            FakeExecutablePath = Path.Combine(Root, OperatingSystem.IsWindows() ? "claude.cmd" : "claude");
            File.WriteAllText(FakeExecutablePath, "#!/bin/sh\nexit 0\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    FakeExecutablePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public HarnessStartSpec CreateSpec() => new()
        {
            SessionId = new SessionId("sess-claude-s2"),
            VendorSessionId = "vendor-s2",
            Mode = StartMode.New,
            AgentEpoch = 1,
            WorkingDirectory = Path.Combine(Root, "work"),
            ConfigDirectory = Path.Combine(Root, "cfg"),
            TempDirectory = Path.Combine(Root, "tmp"),
            SystemPromptSnapshot = "sys",
        };

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
