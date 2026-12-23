using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Mcp;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class CapabilitiesAndStoreHotspotTests
{
    private static readonly DateTimeOffset BaseTime = SessionTestFixtures.DefaultTimestampUtc;

    [Test]
    public async Task ToolPolicyCompiler_Maps_Tools_And_Expands_Capabilities_For_All_Three_Providers()
    {
        ToolPolicyCompiler compiler = new();

        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "read_file")).IsEqualTo(CanonicalToolKind.FileRead);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "grep_search")).IsEqualTo(CanonicalToolKind.FileSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "edit_file")).IsEqualTo(CanonicalToolKind.FileWrite);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "run_command")).IsEqualTo(CanonicalToolKind.ShellExec);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "read_url_content")).IsEqualTo(CanonicalToolKind.WebFetch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "search_web")).IsEqualTo(CanonicalToolKind.WebSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "call_mcp_tool")).IsEqualTo(CanonicalToolKind.McpTool);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Antigravity, "unknown_agy")).IsEqualTo(CanonicalToolKind.Unknown);

        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "read_file")).IsEqualTo(CanonicalToolKind.FileRead);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "list_files")).IsEqualTo(CanonicalToolKind.FileSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "list_dir")).IsEqualTo(CanonicalToolKind.FileSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "write_file")).IsEqualTo(CanonicalToolKind.FileWrite);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "search_replace")).IsEqualTo(CanonicalToolKind.FileWrite);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "bash")).IsEqualTo(CanonicalToolKind.ShellExec);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "run_terminal_command")).IsEqualTo(CanonicalToolKind.ShellExec);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "fetch_url")).IsEqualTo(CanonicalToolKind.WebFetch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "web_search")).IsEqualTo(CanonicalToolKind.WebSearch);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "use_tool")).IsEqualTo(CanonicalToolKind.McpTool);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "mcp__srv__op")).IsEqualTo(CanonicalToolKind.McpTool);
        await Assert.That(compiler.MapRawToolName(AgentProviderId.Grok, "unknown_grok")).IsEqualTo(CanonicalToolKind.Unknown);

        ToolPolicySpec policy = new()
        {
            Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch, ToolCapability.McpAccess],
            Denied = [ToolCapability.ShellExec],
            ReadOnlyWorkspace = true,
            AllowedShellPrefixes = ["git status"],
        };

        foreach (AgentProviderId provider in new[] { AgentProviderId.Claude, AgentProviderId.Antigravity, AgentProviderId.Grok })
        {
            CompiledLaunchToolPolicy compiled = compiler.Compile(provider, policy, ["dotnet test"], ["bus"]);
            await Assert.That(compiled.ReadOnlyWorkspace).IsTrue();
            await Assert.That(compiled.DisableWebSearch).IsTrue();
            await Assert.That(compiled.AllowedTools.Count).IsGreaterThan(0);
            await Assert.That(compiled.DisallowedTools.Count).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task SemVerRangeMatcher_Evaluates_All_Operators_And_PreRelease_Ordering()
    {
        await Assert.That(SemVerRangeMatcher.IsMatch("10.0.100", "*")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("10.0.100", ">=10.0.0 <11.0.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("11.0.0", ">=10.0.0 <11.0.0")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.5", "^1.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.0", "^1.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("0.2.5", "^0.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("0.3.0", "^0.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.2.9", "~1.2.3")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.3.0", "~1.2.3")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.0", "<=2.0.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.1", "<=2.0.0")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.1", ">2.0.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.0", "=2.0.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("2.0.1", "=2.0.0")).IsFalse();

        // Pre-release comparisons
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.1", "<1.0.0-alpha.2")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.2", ">1.0.0-alpha.1")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-alpha.1", "<1.0.0-beta.1")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-rc.1", "<1.0.0")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("1.0.0-1", "<1.0.0-alpha")).IsTrue();
        await Assert.That(SemVerRangeMatcher.IsMatch("not-a-semver", ">=1.0.0")).IsFalse();
        await Assert.That(SemVerRangeMatcher.IsMatch(string.Empty, ">=1.0.0")).IsFalse();
    }

    [Test]
    public async Task ClaudeMarkdownImporter_Parses_Yaml_Inline_Lists_With_Quotes_And_Escapes()
    {
        string markdown = """
            ---
            name: review-bot
            description: "Reviews PRs with precision"
            tools: ["Read", "Grep", 'Edit', Bash]
            skills: [alpha, "beta-skill", 'gamma\"quoted']
            ---
            You are a focused reviewer.
            """;

        AgentPackage pkg = ClaudeMarkdownImporter.ImportAgentMarkdown(markdown, "review-bot");

        await Assert.That(pkg.Slug).IsEqualTo("review-bot");
        await Assert.That(pkg.Skills).Contains("alpha");
        await Assert.That(pkg.Skills).Contains("beta-skill");
        await Assert.That(pkg.Skills).Contains("gamma\"quoted");
    }

    [Test]
    public async Task InMemorySessionStore_Filters_ListAsync_And_Streams_Replay_Plus_Live_In_WatchAsync()
    {
        InMemorySessionStore store = new();
        RunId runA = new("run-a");
        RunId runB = new("run-b");

        await store.SaveAsync(SessionTestFixtures.CreateSnapshot(new SessionId("s1"), AgentProviderId.Claude, SessionState.WarmIdle, BaseTime) with { RunId = runA, AgentSlug = "coder" }).ConfigureAwait(false);
        await store.SaveAsync(SessionTestFixtures.CreateSnapshot(new SessionId("s2"), AgentProviderId.Grok, SessionState.AsleepIdle, BaseTime.AddMinutes(1)) with { RunId = runB, AgentSlug = "reviewer" }).ConfigureAwait(false);
        await store.SaveAsync(SessionTestFixtures.CreateSnapshot(new SessionId("s3"), AgentProviderId.Claude, SessionState.AsleepIdle, BaseTime.AddMinutes(2)) with { RunId = runA, AgentSlug = "coder" }).ConfigureAwait(false);

        IReadOnlyList<SessionSummary> byRun = await store.ListAsync(new SessionFilter { RunId = runA }).ConfigureAwait(false);
        await Assert.That(byRun.Count).IsEqualTo(2);
        await Assert.That(byRun[0].SessionId.Value).IsEqualTo("s3");

        IReadOnlyList<SessionSummary> byProvider = await store.ListAsync(new SessionFilter { Provider = AgentProviderId.Grok }).ConfigureAwait(false);
        await Assert.That(byProvider.Count).IsEqualTo(1);

        IReadOnlyList<SessionSummary> byStateAndAgent = await store.ListAsync(new SessionFilter { State = SessionState.AsleepIdle, AgentSlug = "coder" }).ConfigureAwait(false);
        await Assert.That(byStateAndAgent.Count).IsEqualTo(1);
        await Assert.That(byStateAndAgent[0].SessionId.Value).IsEqualTo("s3");

        // Replay + live streaming + deduplication
        SessionId streamSession = new("s-watch");
        await store.AppendAsync(SessionTestFixtures.CreateTurnCompleted(streamSession, "t1", eventId: "w1")).ConfigureAwait(false);
        await store.AppendAsync(SessionTestFixtures.CreateTurnCompleted(streamSession, "t2", eventId: "w2")).ConfigureAwait(false);

        using CancellationTokenSource cts = new();
        List<AgentEvent> observed = [];
        TaskCompletionSource replayComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task watchTask = CollectThreeEventsAsync(store, streamSession, observed, replayComplete, cts);

        // WatchAsync subscribes to live events before yielding replay items, so waiting for replay avoids races.
        await replayComplete.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        store.PublishLive(SessionTestFixtures.CreateContentDelta(streamSession, "item-live", "hi", eventId: "w3"));

        try
        {
            await watchTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation once 3rd event arrives.
        }

        await Assert.That(observed.Count).IsEqualTo(3);
        await Assert.That(observed[0].Sequence).IsEqualTo(1UL);
        await Assert.That(observed[1].Sequence).IsEqualTo(2UL);
        await Assert.That(observed[2].Sequence).IsEqualTo(0UL);
        await Assert.That(await store.DeleteAsync(new SessionId("s2")).ConfigureAwait(false)).IsTrue();
    }

    private static async Task CollectThreeEventsAsync(
        InMemorySessionStore store,
        SessionId sessionId,
        List<AgentEvent> observed,
        TaskCompletionSource replayComplete,
        CancellationTokenSource cts)
    {
        await foreach (AgentEvent evt in store.WatchAsync(sessionId, afterSequence: 0, cts.Token).ConfigureAwait(false))
        {
            observed.Add(evt);
            if (observed.Count == 2)
            {
                replayComplete.TrySetResult();
            }
            else if (observed.Count == 3)
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task DirectAgentClient_AttachSessionAsync_Replays_Journal_And_Builds_Gateway_Upstreams()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemorySessionStore store = new();
        InMemoryCapabilityRegistry registry = CreateGatewayRegistry();
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        WorkerMcpServer mcpServer = new();
        await using (mcpServer.ConfigureAwait(false))
        {
            DirectAgentClient client = CreateGatewayTestClient(registry, mcpServer, store, driver, time);
            await using (client.ConfigureAwait(false))
            {
                await Assert.That(async () => await client.AttachSessionAsync(new SessionId("missing")).ConfigureAwait(false))
                    .Throws<SessionNotFoundException>();

                SessionId sid = new("sess-attach-1");
                await store.SaveAsync(SessionTestFixtures.CreateSnapshot(sid, AgentProviderId.Claude, SessionState.AsleepIdle, BaseTime) with
                {
                    AgentSlug = "gateway-agent",
                    VendorSessionId = "vendor-prev",
                }).ConfigureAwait(false);
                await store.AppendAsync(SessionTestFixtures.CreateTurnCompleted(sid, "t1", eventId: "att-1")).ConfigureAwait(false);

                IAgentSession attached = await client.AttachSessionAsync(sid).ConfigureAwait(false);
                await Assert.That(attached.Id).IsEqualTo(sid);
                await Assert.That(attached.CurrentSnapshot.LastSequence).IsEqualTo(1UL);
                await Assert.That(await client.AttachSessionAsync(sid).ConfigureAwait(false)).IsSameReferenceAs(attached);

                IAgentSession created = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = Path.GetTempPath(),
                    Agent = "gateway-agent",
                    ProviderOverride = AgentProviderId.Claude,
                }).ConfigureAwait(false);
                await Assert.That(created.Provider).IsEqualTo(AgentProviderId.Claude);
            }
        }
    }

    private static InMemoryCapabilityRegistry CreateGatewayRegistry()
    {
        InMemoryCapabilityRegistry registry = new();
        registry.RegisterMcpServer(new StreamableHttpMcpServer
        {
            Name = "http-srv",
            Endpoint = new Uri("https://example.com/mcp"),
            StaticHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Test"] = "1" },
        });
        registry.RegisterMcpServer(new LegacySseMcpServer
        {
            Name = "sse-srv",
            SseEndpoint = new Uri("https://example.com/sse"),
        });
        registry.RegisterAgent(new AgentPackage
        {
            Slug = "gateway-agent",
            Version = "1.0.0",
            DisplayName = "Gateway Agent",
            Description = "Uses HTTP and SSE MCP servers",
            SystemPrompt = "You are a helpful agent.",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            Tools = new ToolPolicySpec(),
            McpServers = ["http-srv", "sse-srv", "missing-srv"],
            McpToolFilters = new Dictionary<string, McpToolFilter>(StringComparer.Ordinal)
            {
                ["http-srv"] = new McpToolFilter { AllowedTools = ["read"], DeniedTools = ["delete"] },
            },
        });
        return registry;
    }

    private static DirectAgentClient CreateGatewayTestClient(
        InMemoryCapabilityRegistry registry,
        WorkerMcpServer mcpServer,
        InMemorySessionStore store,
        InMemoryHarnessDriver driver,
        FakeTimeProvider time) => new(new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            McpServer = mcpServer,
            ProcessHost = new AgentSdk.Hosting.Processes.Testing.FakeProcessHost(time),
            Journal = store,
            Registry = store,
            TimeProvider = time,
            Drivers = [driver],
            SessionStateRootDirectory = Path.Combine(Path.GetTempPath(), $"agentsdk-attach-{Guid.NewGuid():N}"),
        });
}
