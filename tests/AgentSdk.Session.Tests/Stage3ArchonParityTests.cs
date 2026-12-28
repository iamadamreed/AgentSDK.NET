using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Permissions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class Stage3ArchonParityTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] ExpectedErrors = ["upstream-503"];
    private static readonly string[] ExpectedExplicitTools = ["Read", "Grep"];
    private static readonly string[] ExpectedCustomAllowedTools =
    [
        "Read",
        "ToolSearch",
        "mcp__agentsdk-worker__*",
        "mcp__assistant__*",
        "mcp__channel__*",
    ];

    [Test]
    public async Task CompiledToolPermissionPolicy_Handles_ToolDiscovery_And_SkillInvoke_FailClosed()
    {
        string workspace = CreateTempDir("policy");
        try
        {
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [], "ToolSearch", CanonicalToolKind.ToolDiscovery, expected: true).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [], "search_tool", CanonicalToolKind.ToolDiscovery, expected: true).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [], "Skill", CanonicalToolKind.SkillInvoke, expected: false).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.FileRead], [], "ToolSearch", CanonicalToolKind.ToolDiscovery, expected: false).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.McpAccess], [ToolCapability.ToolDiscovery], "ToolSearch", CanonicalToolKind.ToolDiscovery, expected: false).ConfigureAwait(false);
            await AssertToolDecisionAsync(workspace, [ToolCapability.SkillInvoke], [], "Skill", CanonicalToolKind.SkillInvoke, expected: true).ConfigureAwait(false);
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task SessionRuntime_Filters_NonText_And_Subagent_Deltas_And_Forwards_Refusal_Fields()
    {
        string root = CreateTempDir("runtime");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(root, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateFilteredRefusalClaudeScript());

            DirectAgentClient client = CreateDirectClient(root, driver, processHost, time);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.Combine(root, "work"),
                    SystemPromptOverride = "sys",
                }).ConfigureAwait(false);

                TurnResult result = await session.SendAsync(PromptInput.FromText("hi"), new SendOptions { IdempotencyKey = "k-1" }).ConfigureAwait(false);
                await AssertRefusalAndFilteredOutputAsync(result).ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    [Test]
    public async Task DirectAgentClient_Wires_NamedCustomMcpServers_AlwaysLoad_And_SessionOptions_To_LaunchPlan()
    {
        string root = CreateTempDir("client");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(root, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateSimpleSuccessClaudeScript());
            WorkerMcpServer mcpServer = new();
            await using (mcpServer.ConfigureAwait(false))
            {
                string extraBin = CreateTempDir("extra-bin");

                DirectAgentClient client = CreateCustomServerClient(root, driver, processHost, mcpServer, time);
                await using (client.ConfigureAwait(false))
                {
                    IAgentSession session = await client.CreateSessionAsync(
                        CreateFullSessionOptions(root, extraBin),
                        [new NamedCustomMcpServer { Name = "assistant", AlwaysLoad = true }]).ConfigureAwait(false);

                    TurnResult result = await session.SendAsync(PromptInput.FromText("ping"), new SendOptions { IdempotencyKey = "k-1" }).ConfigureAwait(false);
                    await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                    await AssertLaunchPlanOptionsAsync(processHost.LaunchRequests.Single().Plan, extraBin).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteSafe(root);
        }
    }

    private static async Task AssertToolDecisionAsync(
        string workspace,
        ToolCapability[] allowed,
        ToolCapability[] denied,
        string rawToolName,
        CanonicalToolKind kind,
        bool expected)
    {
        CompiledToolPermissionPolicy policy = new(
            new ToolPolicySpec { Allowed = allowed, Denied = denied },
            workspace,
            provider: AgentProviderId.Claude);
        ToolPermissionDecision decision = await policy
            .EvaluateAsync(new ToolPermissionRequest("r1", rawToolName, kind, "{}"))
            .ConfigureAwait(false);
        await Assert.That(decision.Allowed).IsEqualTo(expected);
    }

    private static async Task AssertRefusalAndFilteredOutputAsync(TurnResult result)
    {
        await Assert.That(result.ResponseText).IsEqualTo("visible answer");
        await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Refusal);
        await Assert.That(result.StopReason).IsEqualTo("refusal");
        await Assert.That(result.ResultText).IsEqualTo("Cannot comply");
        await Assert.That(result.Errors).IsEquivalentTo(ExpectedErrors);
        await Assert.That(result.NumTurns).IsEqualTo(2);
        await Assert.That(result.DurationApiMs).IsEqualTo(88L);
        await Assert.That(result.RawSubtype).IsEqualTo("success");
        await Assert.That(result.TerminalReason).IsEqualTo("api_error");
        await Assert.That(result.ApiErrorStatus).IsEqualTo(503);
        await Assert.That(result.ApiErrorType).IsEqualTo("overloaded_error");
        await Assert.That(result.ApiErrorOrigin).IsEqualTo("first_party");
        await Assert.That(result.ApiError).IsEqualTo("overloaded");
        await Assert.That(result.SafetyStops).IsEqualTo(1);
    }

    private static async Task AssertLaunchPlanOptionsAsync(AgentSdk.Abstractions.Hosting.AgentLaunchPlan req, string extraBin)
    {
        await Assert.That(HasFlagPair(req.Arguments, "--fallback-model", "claude-fallback")).IsTrue();
        await Assert.That(HasFlagPair(req.Arguments, "--max-turns", "4")).IsTrue();
        await Assert.That(HasFlagPair(req.Arguments, "--max-budget-usd", "2.5")).IsTrue();
        await Assert.That(HasFlagPair(req.Arguments, "--tools", "Grep,Read")).IsTrue();
        await Assert.That(req.Environment["PATH"]).Contains(extraBin, StringComparison.Ordinal);
        await Assert.That(req.Environment["CUSTOM_KEY"]).IsEqualTo("val");
        await Assert.That(req.Environment.ContainsKey("CLAUDE_CODE_DISABLE_BACKGROUND_TASKS")).IsFalse();
        await Assert.That(req.Arguments.Any(static a => string.Equals(a, "--settings", StringComparison.Ordinal))).IsTrue();

        int allowedIdx = -1;
        for (int i = 0; i < req.Arguments.Count - 1; i++)
        {
            if (string.Equals(req.Arguments[i], "--allowedTools", StringComparison.Ordinal))
            {
                allowedIdx = i + 1;
                break;
            }
        }

        await Assert.That(allowedIdx).IsGreaterThan(0);
        string[] allowedTools = req.Arguments[allowedIdx].Split(',');
        await Assert.That(allowedTools).IsEquivalentTo(ExpectedCustomAllowedTools);

        int mcpIdx = -1;
        for (int i = 0; i < req.Arguments.Count - 1; i++)
        {
            if (string.Equals(req.Arguments[i], "--mcp-config", StringComparison.Ordinal))
            {
                mcpIdx = i + 1;
                break;
            }
        }

        await Assert.That(mcpIdx).IsGreaterThan(0);
        string mcpJson = Encoding.UTF8.GetString(req.PreLaunchFiles[req.Arguments[mcpIdx]].Span);
        await Assert.That(mcpJson).Contains("/mcp-custom/", StringComparison.Ordinal);
        await Assert.That(mcpJson).Contains("\"alwaysLoad\":true", StringComparison.Ordinal);
    }

    private static DirectAgentClient CreateDirectClient(
        string root,
        ClaudeHarnessDriver driver,
        FakeProcessHost processHost,
        FakeTimeProvider time) =>
        new(new DirectAgentClientOptions
        {
            Drivers = [driver],
            ProcessHost = processHost,
            SessionStateRootDirectory = Path.Combine(root, "state"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
            TimeProvider = time,
        });

    private static DirectAgentClient CreateCustomServerClient(
        string root,
        ClaudeHarnessDriver driver,
        FakeProcessHost processHost,
        WorkerMcpServer mcpServer,
        FakeTimeProvider time)
    {
        InMemoryCapabilityRegistry registry = new();
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "finn",
            Version = "1.0.0",
            DisplayName = "Finn",
            Description = "Assistant",
            SystemPrompt = "sys",
            Model = new ModelIntent(ModelTier.BalancedCoding, PreferredProvider: AgentProviderId.Claude),
            Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.McpAccess] },
        });

        return new DirectAgentClient(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            McpServer = mcpServer,
            Drivers = [driver],
            ProcessHost = processHost,
            SessionStateRootDirectory = Path.Combine(root, "state"),
            DefaultWorkingDirectory = Path.Combine(root, "work"),
            TimeProvider = time,
            DefaultCustomMcpServers =
            [
                new NamedCustomMcpServer { Name = "channel", AlwaysLoad = true },
            ],
        });
    }

    private static AgentSessionOptions CreateFullSessionOptions(string root, string extraBin) => new()
    {
        Agent = "finn",
        WorkingDirectory = Path.Combine(root, "work"),
        FallbackModel = "claude-fallback",
        CliMaxTurns = 4,
        CliMaxBudgetUsd = 2.5m,
        ExplicitToolSet = ExpectedExplicitTools,
        AdditionalPathDirectories = [extraBin],
        ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal) { ["CUSTOM_KEY"] = "val" },
        DisableBackgroundTasks = false,
        ProviderSettingsJson = """{"cleanupPeriodDays":7}""",
    };

    private static FakeProcessSessionScript CreateFilteredRefusalClaudeScript() =>
        CreateClaudeScript(
            "vendor-s3-refusal",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"SECRET_THINKING "}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"secret\":1}"}}}""",
            """{"type":"stream_event","parent_tool_use_id":"tool-parent-1","event":{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"SUBAGENT_NOISE"}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":3,"delta":{"type":"text_delta","text":"visible answer"}}}""",
            """{"type":"assistant","parent_tool_use_id":"tool-parent-1","message":{"content":[{"type":"text","text":"SUBAGENT_FINAL"}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"stop_reason":"refusal","result":"Cannot comply","errors":["upstream-503"],"num_turns":2,"duration_ms":123,"duration_api_ms":88,"terminal_reason":"api_error","api_error_status":503,"api_error_type":"overloaded_error","api_error_origin":"first_party","api_error":"overloaded","safety_stops":1,"usage":{"input_tokens":10,"output_tokens":5}}""");

    private static FakeProcessSessionScript CreateSimpleSuccessClaudeScript() =>
        CreateClaudeScript(
            "vendor-s3-ok",
            """{"type":"result","subtype":"success","is_error":false,"stop_reason":"end_turn","duration_ms":10,"usage":{"input_tokens":5,"output_tokens":2}}""");

    private static FakeProcessSessionScript CreateClaudeScript(string vendorSessionId, params string[] userResponseLines) => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (line, _) =>
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(line);
            string type = doc.RootElement.GetProperty("type").GetString()!;
            if (string.Equals(type, "control_request", StringComparison.Ordinal))
            {
                string init = $$"""{"type":"system","subtype":"init","session_id":"{{vendorSessionId}}","model":"claude-test","claude_code_version":"2.1.358"}""";
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([FakeProcessSessionScript.Utf8(init)]);
            }

            if (string.Equals(type, "user", StringComparison.Ordinal))
            {
                ReadOnlyMemory<byte>[] frames = new ReadOnlyMemory<byte>[userResponseLines.Length];
                for (int i = 0; i < userResponseLines.Length; i++)
                {
                    frames[i] = FakeProcessSessionScript.Utf8(userResponseLines[i]);
                }

                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(frames);
            }

            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        },
    };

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

    private static string CreateExecutable(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static string CreateTempDir(string label)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-s3-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteSafe(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
