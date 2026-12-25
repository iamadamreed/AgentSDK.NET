using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Accounts;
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
/// CLI flag ordering follows the verified <c>grok 1.0.116</c> grammar: top-level-only flags (<c>--no-memory</c>,
/// <c>--no-plan</c>, optional <c>--no-subagents</c>, optional <c>--disable-web-search</c>, optional
/// <c>--system-prompt-file</c>, optional <c>--rules</c>) precede <c>agent</c>; agent flags (<c>--no-leader</c>,
/// optional <c>--model</c>, optional <c>--reasoning-effort</c>, optional <c>--plugin-dir</c>) sit between
/// <c>agent</c> and <c>stdio</c>.
/// </para>
/// </remarks>
public sealed class GrokHarnessDriver : AcpHarnessDriverBase, IHarnessDriver
{
    private const string DefaultExecutableName = "grok";
    private const string AuthFileName = "auth.json";
    private const string ConfigFileName = "config.toml";
    private const string SystemPromptFileName = "system-prompt.txt";
    private const string RulesEnvironmentVariable = "AGENTSDK_GROK_RULES";

    private static readonly string[] s_authEnvVars =
    [
        "XAI_API_KEY",
    ];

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
    void IHarnessDriver.StageForkSessionFiles(
        string sourceConfigDirectory,
        string targetConfigDirectory,
        string vendorSessionId) =>
        StageForkSessionFiles(sourceConfigDirectory, targetConfigDirectory, vendorSessionId);

    /// <summary>
    /// Copies the minimal Grok session files needed to fork <paramref name="vendorSessionId"/>
    /// across isolated <see cref="HarnessStartSpec.ConfigDirectory"/> roots.
    /// </summary>
    /// <param name="sourceConfigDir">Source session's isolated configuration root directory.</param>
    /// <param name="targetConfigDir">Target forked session's isolated configuration root directory.</param>
    /// <param name="vendorSessionId">The parent vendor session identifier to stage.</param>
    public static void StageForkSessionFiles(string sourceConfigDir, string targetConfigDir, string vendorSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceConfigDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetConfigDir);
        ValidateSessionIdentifierSegment(vendorSessionId);

        string fullSource = Path.GetFullPath(sourceConfigDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetConfigDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullSource, fullTarget, StringComparison.Ordinal))
        {
            return;
        }

        string sourceSessionsDir = Path.Combine(fullSource, "grok-home", "sessions");
        if (!Directory.Exists(sourceSessionsDir))
        {
            return;
        }

        string targetSessionsDir = Path.Combine(fullTarget, "grok-home", "sessions");
        foreach (string cwdDir in Directory.EnumerateDirectories(sourceSessionsDir))
        {
            string sourceSessionDir = Path.Combine(cwdDir, vendorSessionId);
            if (!Directory.Exists(sourceSessionDir))
            {
                continue;
            }

            string targetSessionDir = Path.Combine(targetSessionsDir, Path.GetFileName(cwdDir), vendorSessionId);
            CopySessionDirectoryWithoutLocks(sourceSessionDir, targetSessionDir);
        }
    }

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

        ScrubAuthEnvironment(environment);

        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(StringComparer.Ordinal);
        List<CredentialBinding> credentials = [];

        if (spec.AccountAuth is { } auth)
        {
            ApplyAccountAuth(auth, grokHomeDir, environment, preLaunchFiles, credentials);
        }

        string? systemPromptPath = null;
        if (!string.IsNullOrWhiteSpace(spec.SystemPromptSnapshot))
        {
            systemPromptPath = Path.Combine(grokHomeDir, SystemPromptFileName);
            preLaunchFiles[systemPromptPath] = Encoding.UTF8.GetBytes(spec.SystemPromptSnapshot);
        }

        IReadOnlyList<string> arguments = BuildArguments(spec, systemPromptPath);

        return new AgentLaunchPlan
        {
            ExecutablePath = executablePath,
            Arguments = arguments,
            WorkingDirectory = spec.WorkingDirectory,
            Environment = environment,
            PreLaunchFiles = preLaunchFiles,
            Credentials = credentials,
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

    private static void ScrubAuthEnvironment(Dictionary<string, string> environment)
    {
        foreach (string key in s_authEnvVars)
        {
            environment.Remove(key);
        }
    }

    private static void ApplyAccountAuth(
        AccountAuthMaterial auth,
        string grokHomeDir,
        Dictionary<string, string> environment,
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles,
        List<CredentialBinding> credentials)
    {
        switch (auth.Kind)
        {
            case AccountAuthKind.ApiKey:
                credentials.Add(new CredentialBinding(
                    "xai-api-key",
                    "XAI_API_KEY",
                    CredentialDeliveryMode.EnvironmentValue,
                    auth.SecretBytes));
                break;

            case AccountAuthKind.AuthFile:
                preLaunchFiles[Path.Combine(grokHomeDir, AuthFileName)] = auth.SecretBytes;
                break;

            case AccountAuthKind.ManagedProfileDirectory:
                environment["GROK_HOME"] = ValidateAndCanonicalizeProfileDirectory(auth.ProfileDirectory);
                break;

            case AccountAuthKind.ExternalTokenCommand:
                if (string.IsNullOrWhiteSpace(auth.AuthCommand))
                {
                    throw new ArgumentException("AuthCommand must not be empty or whitespace.", nameof(auth));
                }

                preLaunchFiles[Path.Combine(grokHomeDir, ConfigFileName)] = SerializeAuthConfigToml(auth.AuthCommand);
                break;

            default:
                throw new ArgumentException($"Unsupported AccountAuthKind '{auth.Kind}' for Grok harness.", nameof(auth));
        }
    }

    private static string ValidateAndCanonicalizeProfileDirectory(string? profileDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
        {
            throw new ArgumentException("ProfileDirectory must not be empty or whitespace.", nameof(profileDirectory));
        }

        if (!Path.IsPathRooted(profileDirectory))
        {
            throw new ArgumentException($"ProfileDirectory must be an absolute rooted path: '{profileDirectory}'.", nameof(profileDirectory));
        }

        return Path.GetFullPath(profileDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static byte[] SerializeAuthConfigToml(string authCommand)
    {
        string escaped = EscapeTomlBasicString(authCommand);
        return Encoding.UTF8.GetBytes($"[auth]\nauth_provider_command = \"{escaped}\"\n");
    }

    private static string EscapeTomlBasicString(string value)
    {
        StringBuilder builder = new(value.Length);
        foreach (char ch in value)
        {
            switch (ch)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                default:
                    if (ch < 0x20 || ch == 0x7F)
                    {
                        builder.Append("\\u");
                        builder.Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        return builder.ToString();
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

    private static List<string> BuildArguments(HarnessStartSpec spec, string? systemPromptPath)
    {
        // Grok 1.0.116 CLI grammar: top-level-only flags precede 'agent'; agent flags precede 'stdio'.
        List<string> args = ["--no-memory", "--no-plan"];

        if (string.IsNullOrWhiteSpace(spec.Bundle?.AgentsFilePath))
        {
            args.Add("--no-subagents");
        }

        if (IsWebSearchDisallowed(spec.DisallowedTools))
        {
            args.Add("--disable-web-search");
        }

        if (!string.IsNullOrWhiteSpace(systemPromptPath))
        {
            args.Add("--system-prompt-file");
            args.Add(systemPromptPath);
        }

        if (spec.Bundle?.ExtraEnvironment.TryGetValue(RulesEnvironmentVariable, out string? rules) == true
            && !string.IsNullOrWhiteSpace(rules))
        {
            args.Add("--rules");
            args.Add(rules);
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

    private static void ValidateSessionIdentifierSegment(string vendorSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vendorSessionId);
        if (string.Equals(vendorSessionId, ".", StringComparison.Ordinal)
            || string.Equals(vendorSessionId, "..", StringComparison.Ordinal)
            || vendorSessionId.Contains('/', StringComparison.Ordinal)
            || vendorSessionId.Contains('\\', StringComparison.Ordinal)
            || vendorSessionId.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid vendor session identifier '{vendorSessionId}'.", nameof(vendorSessionId));
        }
    }

    private static void CopySessionDirectoryWithoutLocks(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string filePath in Directory.EnumerateFiles(sourceDir))
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(filePath, Path.Combine(targetDir, fileName), overwrite: true);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopySessionDirectoryWithoutLocks(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }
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
