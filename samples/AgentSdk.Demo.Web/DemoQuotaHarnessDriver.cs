using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Minimal scripted <see cref="IHarnessDriver"/> used inside the Account Pool Lab
/// to drive real <see cref="AgentSdk.Session.Runtime.SessionRuntime"/> turns over
/// <see cref="AgentSdk.Hosting.Processes.Testing.FakeProcessHost"/> without referencing <c>AgentSdk.Testing</c>.
/// </summary>
internal sealed class DemoQuotaHarnessDriver : IHarnessDriver
{
    private readonly Func<SessionId, ulong, DateTimeOffset, IReadOnlyList<AgentEvent>> _eventFactory;
    private readonly List<HarnessStartSpec> _plannedSpecs = [];
    private readonly Lock _gate = new();

    public DemoQuotaHarnessDriver(
        AgentProviderId providerId,
        Func<SessionId, ulong, DateTimeOffset, IReadOnlyList<AgentEvent>> eventFactory)
    {
        ArgumentNullException.ThrowIfNull(eventFactory);
        ProviderId = providerId;
        _eventFactory = eventFactory;
        StaticCapabilities = new AgentCapabilities(
            SupportsResume: true,
            SupportsFork: true,
            SupportsStructuredOutput: true,
            SupportsImages: true,
            SupportsAudio: true,
            SupportsReasoningEffort: true,
            SupportsHttpMcp: true,
            SupportsStdioMcp: true,
            SupportsWarmMultiTurn: true);
    }

    public AgentProviderId ProviderId { get; }

    public AgentCapabilities StaticCapabilities { get; }

    public IReadOnlyList<HarnessStartSpec> PlannedSpecs
    {
        get
        {
            lock (_gate)
            {
                return [.. _plannedSpecs];
            }
        }
    }

    public AgentLaunchPlan PlanLaunch(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        lock (_gate)
        {
            _plannedSpecs.Add(spec);
        }

        return new AgentLaunchPlan
        {
            ExecutablePath = "/usr/bin/env",
            Arguments = ["demo-quota-agent", spec.SessionId.Value],
            WorkingDirectory = spec.WorkingDirectory,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal),
        };
    }

    public Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(permissionCallback);
        ct.ThrowIfCancellationRequested();

        IHarnessConnection connection = new DemoQuotaHarnessConnection(
            spec,
            StaticCapabilities,
            stdin,
            _eventFactory);
        return Task.FromResult(connection);
    }

    private sealed class DemoQuotaHarnessConnection(
        HarnessStartSpec spec,
        AgentCapabilities negotiatedCapabilities,
        ILineWriter stdin,
        Func<SessionId, ulong, DateTimeOffset, IReadOnlyList<AgentEvent>> eventFactory) : IHarnessConnection
    {
        private ulong _lastProcessedLine;

        public AgentCapabilities NegotiatedCapabilities { get; } = negotiatedCapabilities;

        public string VendorSessionId { get; } = string.Concat("demo-vendor-", spec.SessionId.Value);

        public bool IsQuiet { get; private set; } = true;

        public ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
            ulong lineNumber,
            ReadOnlyMemory<byte> line,
            DateTimeOffset readAtUtc,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (lineNumber <= _lastProcessedLine)
            {
                return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
            }

            _lastProcessedLine = lineNumber;
            string text = Encoding.UTF8.GetString(line.Span);
            if (!text.StartsWith("turn:", StringComparison.Ordinal))
            {
                return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
            }

            IReadOnlyList<AgentEvent> events = eventFactory(spec.SessionId, lineNumber, readAtUtc);
            IsQuiet = true;
            return ValueTask.FromResult(events);
        }

        public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo) => [];

        public ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default)
        {
            IsQuiet = false;
            ReadOnlyMemory<byte> payload = Encoding.UTF8.GetBytes(string.Concat("turn:", sendKey));
            return stdin.WriteLineAsync(payload, ct);
        }

        public ValueTask CancelTurnAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask CloseAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
