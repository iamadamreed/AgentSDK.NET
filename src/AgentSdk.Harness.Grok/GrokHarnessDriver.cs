using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Harness.Acp;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Grok;

/// <summary>
/// Harness driver for Grok Build (<c>grok agent stdio</c>) using ACP v1 JSON-RPC 2.0 over stdio.
/// </summary>
/// <remarks>
/// <para>
/// Isolates both <c>HOME</c> and <c>GROK_HOME</c> under <see cref="HarnessStartSpec.ConfigDirectory"/> so Grok's
/// default external compatibility discovery cannot load host configuration files.
/// </para>
/// <para>
/// CLI flag ordering follows the <c>grok agent stdio</c> grammar: top-level flags (<c>--no-memory</c>,
/// optional <c>--disable-web-search</c>) precede <c>agent</c>; agent flags (<c>--no-leader</c>, optional
/// <c>--model</c>, optional <c>--reasoning-effort</c>, optional <c>--plugin-dir</c>) sit between <c>agent</c> and <c>stdio</c>.
/// </para>
/// </remarks>
public sealed class GrokHarnessDriver : AcpHarnessDriverBase
{
    private const string DefaultExecutableName = "grok";

    internal static readonly AgentCapabilities Capabilities = new(
        SupportsResume: true,
        SupportsFork: true,
        SupportsStructuredOutput: false,
        SupportsImages: true,
        SupportsAudio: false,
        SupportsReasoningEffort: true,
        SupportsHttpMcp: true,
        SupportsStdioMcp: true,
        SupportsWarmMultiTurn: true);

    private readonly string? _executablePathOverride;
    private readonly string? _hostSearchPath;
    private readonly string[] _candidatePaths;

    /// <summary>
    /// Initializes a new instance of the <see cref="GrokHarnessDriver"/> class.
    /// </summary>
    /// <param name="executablePath">Optional explicit path or command name overriding <c>grok</c> lookup.</param>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    public GrokHarnessDriver(string? executablePath = null, TimeProvider? timeProvider = null)
        : base(timeProvider)
    {
        if (executablePath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        }

        _executablePathOverride = executablePath;
        _hostSearchPath = Environment.GetEnvironmentVariable("PATH");
        _candidatePaths = BuildCandidatePaths(Environment.GetEnvironmentVariable("HOME"));
    }

    /// <inheritdoc />
    public override AgentProviderId ProviderId => AgentProviderId.Grok;

    /// <inheritdoc />
    public override AgentCapabilities StaticCapabilities => Capabilities;

    /// <inheritdoc />
    protected override bool SupportsLegacySseMcp => true;

    /// <inheritdoc />
    protected override string? GetExecutableDirectory(HarnessStartSpec spec)
    {
        string resolved = ResolveExecutablePath();
        return Path.GetDirectoryName(resolved);
    }

    /// <inheritdoc />
    protected override AgentLaunchPlan PlanProviderLaunch(
        HarnessStartSpec spec,
        IReadOnlyDictionary<string, string> cleanEnvironment)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(cleanEnvironment);

        string executablePath = ResolveExecutablePath();
        string homeDir = Path.Combine(spec.ConfigDirectory, "home");
        string grokHomeDir = Path.Combine(spec.ConfigDirectory, "grok-home");

        // Isolate both HOME and GROK_HOME so default externalCompat cannot read host ~/.claude or ~/.cursor.
        Dictionary<string, string> environment = new(cleanEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
            ["GROK_HOME"] = grokHomeDir,
        };

        IReadOnlyList<string> arguments = BuildArguments(spec);

        return new AgentLaunchPlan
        {
            ExecutablePath = executablePath,
            Arguments = arguments,
            WorkingDirectory = spec.WorkingDirectory,
            Environment = environment,
            PreLaunchFiles = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal),
            Credentials = [],
        };
    }

    /// <inheritdoc />
    protected override AcpHarnessConnectionBase CreateAcpConnection(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback)
    {
        return new GrokHarnessConnection(spec, rpc, permissionCallback, Capabilities, TimeProvider);
    }

    private string ResolveExecutablePath()
    {
        if (_executablePathOverride is not null)
        {
            return ExecutableResolver.Resolve(
                ProviderId,
                _executablePathOverride,
                candidatePaths: null,
                searchPath: _hostSearchPath);
        }

        return ExecutableResolver.Resolve(
            ProviderId,
            DefaultExecutableName,
            candidatePaths: _candidatePaths,
            searchPath: _hostSearchPath);
    }

    private static string[] BuildCandidatePaths(string? hostHome)
    {
        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(hostHome))
        {
            candidates.Add(Path.Combine(hostHome, ".grok", "bin", DefaultExecutableName));
            candidates.Add(Path.Combine(hostHome, ".local", "bin", DefaultExecutableName));
        }

        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/opt/homebrew/bin/grok");
            candidates.Add("/usr/local/bin/grok");
        }

        return [.. candidates];
    }

    private static List<string> BuildArguments(HarnessStartSpec spec)
    {
        // Grok 1.0.116 CLI grammar: top-level flags precede 'agent'; agent flags precede 'stdio'.
        List<string> args = ["--no-memory"];

        if (IsWebSearchDisallowed(spec.DisallowedTools))
        {
            args.Add("--disable-web-search");
        }

        args.Add("agent");
        args.Add("--no-leader");

        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.Add("--model");
            args.Add(spec.Model);
        }

        if (spec.Effort is { } effort)
        {
            args.Add("--reasoning-effort");
            args.Add(GrokHarnessConnection.MapReasoningEffort(effort));
        }

        if (!string.IsNullOrWhiteSpace(spec.Bundle?.PluginDirectory))
        {
            args.Add("--plugin-dir");
            args.Add(spec.Bundle.PluginDirectory);
        }

        args.Add("stdio");
        return args;
    }

    private static bool IsWebSearchDisallowed(IReadOnlyList<string> disallowedTools)
    {
        foreach (string tool in disallowedTools)
        {
            if (string.Equals(tool, "WebSearch", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tool, "web_search", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
