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
/// <para>
/// Grok's MCP image extractor requires <c>&gt;= 1,024</c> base64 characters (~768 B), <c>&lt;= 10 MiB</c>,
/// at most 5 images per tool result, MIME type <c>png</c>, <c>jpeg</c>, <c>gif</c>, <c>webp</c>, <c>bmp</c>,
/// or <c>tiff</c>, a non-error tool result, and a vision-capable model such as <c>grok-4.7</c>.
/// </para>
/// <para>
/// When <see cref="HarnessStartSpec.DisableBackgroundTasks"/> is <see langword="true"/>, the driver sets
/// <c>GROK_AUTO_WAKE=false</c> (unless already specified). Note that bash and monitor completions still fall
/// back to Grok's <c>InjectNotification</c> path, surfacing synthetic <c>notifications-*</c> prompts.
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
        SupportsWarmMultiTurn: true)
    {
        SupportsMcpImageResults = true,
        SupportsFallbackModel = false,
        SupportsBackgroundTasks = true,
    };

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

    /// <summary>Gets the provider identifier for Grok (<c>grok</c>).</summary>
    public override AgentProviderId ProviderId => AgentProviderId.Grok;

    /// <summary>Gets the baseline static capabilities supported by Grok.</summary>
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
            CopyDirectoryRecursive(
                sourceSessionDir,
                targetSessionDir,
                static filePath => !Path.GetFileName(filePath).EndsWith(".lock", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <inheritdoc />
    protected override bool SupportsLegacySseMcp => true;

    /// <inheritdoc />
    protected override string? GetExecutableDirectory(HarnessStartSpec spec)
    {
        string resolved = ResolveExecutablePath(_executablePathOverride, DefaultExecutableName, _candidatePaths, _hostSearchPath);
        return Path.GetDirectoryName(resolved);
    }

    /// <inheritdoc />
    protected override AgentLaunchPlan PlanProviderLaunch(
        HarnessStartSpec spec,
        IReadOnlyDictionary<string, string> cleanEnvironment)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(cleanEnvironment);

        string executablePath = ResolveExecutablePath(_executablePathOverride, DefaultExecutableName, _candidatePaths, _hostSearchPath);
        string homeDir = Path.Combine(spec.ConfigDirectory, "home");
        string grokHomeDir = Path.Combine(spec.ConfigDirectory, "grok-home");

        // Isolate both HOME and GROK_HOME so default externalCompat cannot read host ~/.claude or ~/.cursor.
        Dictionary<string, string> environment = new(cleanEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
            ["GROK_HOME"] = grokHomeDir,
        };

        ScrubEnvironmentVariables(environment, s_authEnvVars);

        if (spec.DisableBackgroundTasks && !environment.ContainsKey("GROK_AUTO_WAKE"))
        {
            environment["GROK_AUTO_WAKE"] = "false";
        }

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

        ApplyExtraAuthEnvironment(auth, environment);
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
        if (string.IsNullOrWhiteSpace(hostHome))
        {
            hostHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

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
            args.Add(FormatReasoningEffort(effort));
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
