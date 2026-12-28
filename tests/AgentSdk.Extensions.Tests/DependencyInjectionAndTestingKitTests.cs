using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Storage;
using AgentSdk.BehaviorTree;
using AgentSdk.Testing;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class DependencyInjectionAndTestingKitTests
{
    [Test]
    public async Task AddAgentSdk_Registers_Core_Services_And_Supports_Factory_And_Generic_Harness_Drivers()
    {
        ServiceCollection services = new();
        FakeProcessHost fakeHost = new();
        bool capabilityCallbackCalled = false;
        bool clientCallbackCalled = false;

        services.AddSingleton<IProcessHost>(fakeHost);
        services.AddAgentSdk(options =>
        {
            options.RegisterLocalProcessHost = false;
            options.IdleSleepTimeout = TimeSpan.FromMinutes(3);
            options.ConfigureCapabilities = _ => capabilityCallbackCalled = true;
            options.ConfigureClient = _ => clientCallbackCalled = true;
        });
        services.AddHarnessDriver(_ => new InMemoryHarnessDriver(AgentProviderId.Claude));
        services.AddHarnessDriver<TestGrokDriver>();

        ServiceProvider sp = services.BuildServiceProvider();
        await using (sp.ConfigureAwait(false))
        {
            await Assert.That(sp.GetRequiredService<IProcessHost>()).IsSameReferenceAs(fakeHost);
            await Assert.That(sp.GetRequiredService<ICapabilityRegistry>()).IsNotNull();
            await Assert.That(capabilityCallbackCalled).IsTrue();
            await Assert.That(sp.GetRequiredService<IToolPolicyCompiler>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<IBundleMaterializer>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<ISessionJournal>()).IsSameReferenceAs(sp.GetRequiredService<InMemorySessionStore>());
            await Assert.That(sp.GetRequiredService<ISessionRegistry>()).IsSameReferenceAs(sp.GetRequiredService<InMemorySessionStore>());
            await Assert.That(sp.GetRequiredService<IArtifactStore>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<WorkerMcpServer>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<IAgentClient>()).IsNotNull();
            await Assert.That(clientCallbackCalled).IsTrue();
            await Assert.That(sp.GetRequiredService<IBehaviorTreeEngine>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<IAgentGovernor>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<IRunTreeCoordinator>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<IWorkQueue>()).IsNotNull();
            await Assert.That(sp.GetRequiredService<WorkerToolchainProbe>()).IsNotNull();

            IHarnessDriver[] drivers = [.. sp.GetServices<IHarnessDriver>()];
            await Assert.That(drivers.Length).IsEqualTo(2);
        }
    }

    [Test]
    public async Task WorkerToolchainProbe_Runs_Through_ProcessHostCommandProbeRunner_With_FakeProcessHost()
    {
        FakeTimeProvider time = new(SessionTestFixtures.DefaultTimestampUtc);
        FakeProcessHost fakeHost = new(time, _ => new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8("10.0.100")],
            InitialStderrLines = ["warning: ignored"],
            ExitCode = 0,
        });

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IProcessHost>(fakeHost);
        services.AddAgentSdk(options => options.RegisterLocalProcessHost = false);

        ServiceProvider sp = services.BuildServiceProvider();
        await using (sp.ConfigureAwait(false))
        {
            ICommandProbeRunner runner = sp.GetRequiredService<ICommandProbeRunner>();
            (int exitCode, string stdout) = await runner.RunAsync("dotnet", ["--version"]).ConfigureAwait(false);

            await Assert.That(exitCode).IsEqualTo(0);
            await Assert.That(stdout.Trim()).IsEqualTo("10.0.100");
            await Assert.That(fakeHost.LaunchRequests.Count).IsEqualTo(1);
            await Assert.That(fakeHost.LaunchRequests[0].Plan.ExecutablePath).IsEqualTo("dotnet");
        }
    }

    [Test]
    public async Task AddAgentSdk_Second_Call_Does_Not_Leak_LocalProcessHost_When_First_Disabled_It()
    {
        ServiceCollection services = new();
        services.AddAgentSdk(options => options.RegisterLocalProcessHost = false);
        services.AddAgentSdk();

        await Assert.That(services.Any(static sd => sd.ServiceType == typeof(IProcessHost))).IsFalse();
    }

    [Test]
    public async Task ProcessHostCommandProbeRunner_Handles_Empty_And_Long_Utf8_Lines()
    {
        string longLine = new('é', 320);
        FakeTimeProvider time = new(SessionTestFixtures.DefaultTimestampUtc);
        FakeProcessHost fakeHost = new(time, _ => new FakeProcessSessionScript
        {
            InitialStdoutLines =
            [
                Array.Empty<byte>(),
                FakeProcessSessionScript.Utf8(longLine),
            ],
            ExitCode = 0,
        });

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IProcessHost>(fakeHost);
        services.AddAgentSdk(options => options.RegisterLocalProcessHost = false);

        ServiceProvider sp = services.BuildServiceProvider();
        await using (sp.ConfigureAwait(false))
        {
            ICommandProbeRunner runner = sp.GetRequiredService<ICommandProbeRunner>();
            (int exitCode, string stdout) = await runner.RunAsync("echo", []).ConfigureAwait(false);

            await Assert.That(exitCode).IsEqualTo(0);
            await Assert.That(stdout).IsEqualTo(Environment.NewLine + longLine + Environment.NewLine);
        }
    }

    [Test]
    public async Task FaultInjectingProcessHost_Injects_Faults_Delays_And_Tracks_LaunchCount()
    {
        FakeTimeProvider time = new(SessionTestFixtures.DefaultTimestampUtc);
        FakeProcessHost inner = new(time, _ => new FakeProcessSessionScript { AllowReattach = true });
        FaultInjectingProcessHost faultHost = new(
            inner,
            launchFaultFactory: (_, attempt) => attempt == 1 ? new InvalidOperationException("boom") : null,
            launchDelay: TimeSpan.FromSeconds(2),
            timeProvider: time);

        ProcessLaunchRequest req = new(
            new SessionId("sess-fault"),
            AgentEpoch: 1,
            new AgentLaunchPlan
            {
                ExecutablePath = "/bin/echo",
                Arguments = ["ok"],
                WorkingDirectory = "/tmp",
                Environment = new Dictionary<string, string>(StringComparer.Ordinal),
            });

        await Assert.That(async () =>
        {
            Task<IProcessHandle> pending = faultHost.LaunchAsync(req);
            time.Advance(TimeSpan.FromSeconds(2));
            await pending.ConfigureAwait(false);
        }).Throws<InvalidOperationException>();
        await Assert.That(faultHost.LaunchCount).IsEqualTo(1);

        Task<IProcessHandle> second = faultHost.LaunchAsync(req);
        time.Advance(TimeSpan.FromSeconds(2));
        IProcessHandle handle = await second.ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            await Assert.That(faultHost.LaunchCount).IsEqualTo(2);
            await Assert.That(inner.LaunchRequests.Count).IsEqualTo(1);
            await Assert.That(await faultHost.TryReattachAsync(req.SessionId, req.AgentEpoch).ConfigureAwait(false))
                .IsSameReferenceAs(handle);
        }
    }

    [Test]
    public async Task InMemoryHarnessDriver_And_FakeAgentClient_Record_Interactions()
    {
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        HarnessStartSpec spec = new()
        {
            SessionId = new SessionId("sess-inmem"),
            VendorSessionId = "vendor-1",
            Mode = StartMode.New,
            AgentEpoch = 1,
            WorkingDirectory = "/tmp/work",
            ConfigDirectory = "/tmp/cfg",
            TempDirectory = "/tmp/tmp",
            SystemPromptSnapshot = "test prompt",
        };

        AgentLaunchPlan plan = driver.PlanLaunch(spec);
        await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(1);
        await Assert.That(plan.WorkingDirectory).IsEqualTo("/tmp/work");

        InMemoryHarnessConnection conn = (InMemoryHarnessConnection)await driver
            .OpenConnectionAsync(spec, new NoopLineWriter(), new AllowAllPermissionCallback())
            .ConfigureAwait(false);

        await conn.SendPromptAsync(new PromptInput([new TextContentBlock("ping")]), "k1").ConfigureAwait(false);
        await Assert.That(conn.IsQuiet).IsFalse();
        await Assert.That(conn.SentPrompts.Count).IsEqualTo(1);

        await conn.CancelTurnAsync().ConfigureAwait(false);
        await Assert.That(conn.CancelCount).IsEqualTo(1);
        await Assert.That(conn.IsQuiet).IsTrue();

        await conn.CloseAsync().ConfigureAwait(false);
        await Assert.That(conn.CloseCount).IsEqualTo(1);

        IReadOnlyList<AgentSdk.Abstractions.Events.AgentEvent> emptyLine = await conn
            .OnLineAsync(1, Encoding.UTF8.GetBytes("{}"), SessionTestFixtures.DefaultTimestampUtc)
            .ConfigureAwait(false);
        await Assert.That(emptyLine).IsEmpty();
        await Assert.That(conn.OnProcessExit(new ProcessExitInfo(0, ProcessExitReason.Normal, string.Empty))).IsEmpty();

        FakeAgentClient client = new();
        await using (client.ConfigureAwait(false))
        {
            client.EnqueueRunHandler((r, _) => Task.FromResult(SessionTestFixtures.CreateRunResult(responseText: r.Session.WorkingDirectory)));
            AgentRunResult res = await client.RunAsync(new AgentRunRequest
            {
                Session = SessionTestFixtures.CreateSessionOptions("/tmp/custom"),
                Prompt = "hi",
            }).ConfigureAwait(false);
            await Assert.That(res.Turn.ResponseText).IsEqualTo("/tmp/custom");
            await Assert.That(await client.ListSessionsAsync().ConfigureAwait(false)).IsEmpty();
            await Assert.That(await client.ListWorkersAsync().ConfigureAwait(false)).IsEmpty();
            await Assert.That(async () => await client.CreateSessionAsync(SessionTestFixtures.CreateSessionOptions()).ConfigureAwait(false))
                .Throws<NotSupportedException>();
            await Assert.That(async () => await client.AttachSessionAsync(new SessionId("s1")).ConfigureAwait(false))
                .Throws<NotSupportedException>();
            await Assert.That(async () => await client.ForkSessionAsync(new SessionId("s1")).ConfigureAwait(false))
                .Throws<NotSupportedException>();
        }
    }

    [Test]
    public async Task AddSessionMcpServerProvider_Wires_Generic_And_Factory_Providers_Into_IAgentClient()
    {
        ServiceCollection services = new();
        FakeProcessHost fakeHost = new();
        List<string> observedProviders = [];

        services.AddSingleton<IProcessHost>(fakeHost);
        services.AddAgentSdk(options => options.RegisterLocalProcessHost = false);
        services.AddHarnessDriver(_ => new InMemoryHarnessDriver(AgentProviderId.Claude));
        services.AddSessionMcpServerProvider<TestSessionMcpServerProvider>();
        services.AddSessionMcpServerProvider(_ => DelegateSessionMcpServerProvider.FromSync((_, options) =>
        {
            observedProviders.Add($"factory:{options.Metadata?.GetValueOrDefault("env")}");
            return [new NamedCustomMcpServer { Name = "factory-srv", AlwaysLoad = true }];
        }));

        ServiceProvider sp = services.BuildServiceProvider();
        await using (sp.ConfigureAwait(false))
        {
            TestSessionMcpServerProvider genericProvider = sp.GetServices<ISessionMcpServerProvider>()
                .OfType<TestSessionMcpServerProvider>()
                .Single();
            IAgentClient client = sp.GetRequiredService<IAgentClient>();
            IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
            {
                WorkingDirectory = "/tmp/work",
                SystemPromptOverride = "sys",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["env"] = "staging" },
            }).ConfigureAwait(false);

            await Assert.That(genericProvider.ObservedSessions).Contains(session.Id);
            await Assert.That(observedProviders).Contains("factory:staging");
        }
    }

    private sealed class TestSessionMcpServerProvider : ISessionMcpServerProvider
    {
        public List<SessionId> ObservedSessions { get; } = [];

        public ValueTask<IReadOnlyList<NamedCustomMcpServer>> GetServersAsync(
            SessionId sessionId,
            AgentSessionOptions options,
            CancellationToken ct = default)
        {
            ObservedSessions.Add(sessionId);
            return ValueTask.FromResult<IReadOnlyList<NamedCustomMcpServer>>(
                [new NamedCustomMcpServer { Name = "generic-srv", AlwaysLoad = true }]);
        }
    }

    private sealed class TestGrokDriver : IHarnessDriver
    {
        private readonly InMemoryHarnessDriver _inner = new(AgentProviderId.Grok);
        public AgentProviderId ProviderId => _inner.ProviderId;
        public AgentCapabilities StaticCapabilities => _inner.StaticCapabilities;
        public AgentLaunchPlan PlanLaunch(HarnessStartSpec spec) => _inner.PlanLaunch(spec);
        public Task<IHarnessConnection> OpenConnectionAsync(
            HarnessStartSpec spec,
            ILineWriter stdin,
            IRuntimePermissionCallback permissionCallback,
            CancellationToken ct = default) => _inner.OpenConnectionAsync(spec, stdin, permissionCallback, ct);
    }

    private sealed class NoopLineWriter : ILineWriter
    {
        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class AllowAllPermissionCallback : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true, Reason: "test"));
    }
}
