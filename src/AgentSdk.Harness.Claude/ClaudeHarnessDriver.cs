using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Harness.Claude;

/// <summary>
/// Harness driver for Claude Code using native bidirectional <c>stream-json</c> NDJSON over stdio.
/// </summary>
/// <remarks>
/// <para>
/// Host <c>PATH</c> and <c>HOME</c> are captured at construction so <see cref="ExecutableResolver.Resolve"/>
/// resolves the CLI's real symlink target path before overriding <c>HOME</c> and <c>CLAUDE_CONFIG_DIR</c> in the
/// isolated child environment.
/// </para>
/// <para>
/// Pure skills are staged under <c>$CLAUDE_CONFIG_DIR/skills</c>; this driver intentionally never passes
/// <c>--plugin-dir</c> or undocumented <c>--session-mirror</c>. Launches disable nonessential traffic, telemetry,
/// auto-updates, auto-memory (<c>CLAUDE_CODE_DISABLE_AUTO_MEMORY=1</c>), and claude.ai MCP servers, pass
/// <c>--setting-sources ""</c>, and set <c>CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1</c> plus default denies for
/// background/cron tools when <see cref="HarnessStartSpec.DisableBackgroundTasks"/> is enabled.
/// </para>
/// </remarks>
public sealed class ClaudeHarnessDriver : HarnessDriverBase, IHarnessDriver
{
    private const string DefaultExecutableName = "claude";
    private const string SystemPromptFileName = "system-prompt.txt";
    private const string McpConfigFileName = "mcp-config.json";
    private const string SettingsFileName = "settings.json";
    private const string CredentialsFileName = ".credentials.json";
    private const string ClaudeStateFileName = ".claude.json";
    private const long SyntheticOAuthExpiresAtUnixMs = 4_102_444_800_000L;

    private static readonly string[] s_authEnvVars =
    [
        "ANTHROPIC_API_KEY",
        "ANTHROPIC_AUTH_TOKEN",
        "ANTHROPIC_PROFILE",
        "ANTHROPIC_CONFIG_DIR",
        "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR",
        "CLAUDE_CODE_OAUTH_TOKEN",
        "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR",
    ];

    // Confirmed present in live claude 2.1.358 init.tools; denied when DisableBackgroundTasks is true.
    private static readonly string[] s_backgroundTaskTools =
    [
        "CronCreate",
        "CronDelete",
        "CronList",
        "Monitor",
        "PushNotification",
        "RemoteTrigger",
        "ScheduleWakeup",
    ];

    private static readonly byte[] s_onboardingSeedJson = "{\"hasCompletedOnboarding\":true}"u8.ToArray();

    internal static readonly AgentCapabilities Capabilities = new(
        SupportsResume: true,
        SupportsFork: true,
        SupportsStructuredOutput: true,
        SupportsImages: true,
        SupportsAudio: false,
        SupportsReasoningEffort: true,
        SupportsHttpMcp: true,
        SupportsStdioMcp: true,
        SupportsWarmMultiTurn: true)
    {
        SupportsMcpImageResults = true,
        SupportsFallbackModel = true,
        SupportsBackgroundTasks = true,
    };

    private readonly ClaudeHarnessDriverOptions _options;
    private readonly string? _executablePathOverride;
    private readonly string? _hostSearchPath;
    private readonly string[] _candidatePaths;
    private readonly TimeProvider _timeProvider;

#pragma warning disable RS0026 // Distinct non-ambiguous first parameter types (string? vs ClaudeHarnessDriverOptions).
    /// <summary>
    /// Initializes a new instance of <see cref="ClaudeHarnessDriver"/>.
    /// </summary>
    /// <param name="executablePath">Optional explicit path or command name overriding <c>claude</c> lookup.</param>
    /// <param name="timeProvider">Optional time provider used for synthetic exit event timestamps.</param>
    public ClaudeHarnessDriver(string? executablePath = null, TimeProvider? timeProvider = null)
        : this(new ClaudeHarnessDriverOptions { ExecutablePath = executablePath }, timeProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="ClaudeHarnessDriver"/> with explicit driver options.
    /// </summary>
    /// <param name="options">Driver configuration options.</param>
    /// <param name="timeProvider">Optional time provider used for synthetic exit event timestamps.</param>
    public ClaudeHarnessDriver(ClaudeHarnessDriverOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ExecutablePath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(options.ExecutablePath, nameof(options));
        }

        _options = options;
        _executablePathOverride = options.ExecutablePath;
        _hostSearchPath = Environment.GetEnvironmentVariable("PATH");
        _candidatePaths = BuildCandidatePaths(Environment.GetEnvironmentVariable("HOME"));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }
#pragma warning restore RS0026

    /// <summary>Gets the provider identifier for Claude (<c>claude</c>).</summary>
    public override AgentProviderId ProviderId => AgentProviderId.Claude;

    /// <summary>Gets the baseline static capabilities supported by Claude.</summary>
    public override AgentCapabilities StaticCapabilities => Capabilities;

    /// <inheritdoc />
    void IHarnessDriver.StageForkSessionFiles(
        string sourceConfigDirectory,
        string targetConfigDirectory,
        string vendorSessionId) =>
        StageForkSessionFiles(sourceConfigDirectory, targetConfigDirectory, vendorSessionId);

    /// <summary>
    /// Copies the minimal Claude session transcript files needed to fork <paramref name="vendorSessionId"/>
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

        string fullSource = CanonicalizeDirectoryPath(sourceConfigDir);
        string fullTarget = CanonicalizeDirectoryPath(targetConfigDir);
        if (string.Equals(fullSource, fullTarget, StringComparison.Ordinal))
        {
            return;
        }

        string sourceProjectsDir = Path.Combine(fullSource, "claude", "projects");
        if (!Directory.Exists(sourceProjectsDir))
        {
            return;
        }

        string targetProjectsDir = Path.Combine(fullTarget, "claude", "projects");
        string transcriptFileName = string.Concat(vendorSessionId, ".jsonl");

        foreach (string projectDir in Directory.EnumerateDirectories(sourceProjectsDir))
        {
            string projectName = Path.GetFileName(projectDir);
            string targetProjectDir = Path.Combine(targetProjectsDir, projectName);

            string sourceTranscript = Path.Combine(projectDir, transcriptFileName);
            if (File.Exists(sourceTranscript))
            {
                Directory.CreateDirectory(targetProjectDir);
                File.Copy(sourceTranscript, Path.Combine(targetProjectDir, transcriptFileName), overwrite: true);
            }

            string sourceSidecarDir = Path.Combine(projectDir, vendorSessionId);
            if (Directory.Exists(sourceSidecarDir))
            {
                CopyDirectoryRecursive(sourceSidecarDir, Path.Combine(targetProjectDir, vendorSessionId));
            }
        }
    }

    /// <summary>Opens a Claude <c>stream-json</c> connection and sends the initial control handshake.</summary>
    public override async Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(permissionCallback);

        ClaudeHarnessConnection connection = new(spec, stdin, permissionCallback, Capabilities, initialLastLineNumber: 0, _timeProvider);
        await connection.SendInitializeAsync(ct).ConfigureAwait(false);
        return connection;
    }

    /// <inheritdoc />
    protected override void ValidateSpec(HarnessStartSpec spec)
    {
        base.ValidateSpec(spec);

        if (spec.Mode is not (StartMode.New or StartMode.Resume or StartMode.Fork))
        {
            throw new ArgumentException($"Unsupported StartMode '{spec.Mode}' for Claude harness.", nameof(spec));
        }
    }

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
        // Canonicalize to avoid macOS Keychain path-hash drift from trailing separators.
        string claudeConfigDir = CanonicalizeDirectoryPath(Path.Combine(spec.ConfigDirectory, "claude"));
        string systemPromptPath = Path.Combine(claudeConfigDir, SystemPromptFileName);
        string mcpConfigPath = Path.Combine(claudeConfigDir, McpConfigFileName);

        Dictionary<string, string> environment = new(cleanEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
            ["CLAUDE_CONFIG_DIR"] = claudeConfigDir,
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
            ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1",
            ["DISABLE_TELEMETRY"] = "1",
            ["DISABLE_AUTOUPDATER"] = "1",
            ["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false",
        };

        if (spec.DisableBackgroundTasks)
        {
            environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"] = "1";
        }

        ScrubEnvironmentVariables(environment, s_authEnvVars);

        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(StringComparer.Ordinal)
        {
            [systemPromptPath] = Encoding.UTF8.GetBytes(spec.SystemPromptSnapshot),
            [mcpConfigPath] = SerializeMcpConfig(spec.McpServers),
        };

        string? settingsPath = StageSettingsFile(claudeConfigDir, _options.DefaultSettings, spec.ProviderOptionsJson, preLaunchFiles);

        List<CredentialBinding> credentials = [];
        if (spec.AccountAuth is { } auth)
        {
            ApplyAccountAuth(auth, claudeConfigDir, environment, preLaunchFiles, credentials);
        }

        IReadOnlyList<string> arguments = BuildArguments(spec, mcpConfigPath, systemPromptPath, settingsPath, _options);
        ValidateBareModeAuthCompatibility(arguments, environment, credentials);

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

    private static string CanonicalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void ApplyAccountAuth(
        AccountAuthMaterial auth,
        string claudeConfigDir,
        Dictionary<string, string> environment,
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles,
        List<CredentialBinding> credentials)
    {
        switch (auth.Kind)
        {
            case AccountAuthKind.StaticOAuthToken:
                if (auth.PreferFileDescriptor)
                {
                    credentials.Add(new CredentialBinding(
                        "claude-oauth-token",
                        "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR",
                        CredentialDeliveryMode.FileDescriptor,
                        auth.SecretBytes)
                    {
                        FallbackValueEnvVar = "CLAUDE_CODE_OAUTH_TOKEN",
                    });
                }
                else
                {
                    preLaunchFiles[Path.Combine(claudeConfigDir, CredentialsFileName)] = SerializeOAuthCredentials(auth.SecretBytes.Span);
                    preLaunchFiles[Path.Combine(claudeConfigDir, ClaudeStateFileName)] = s_onboardingSeedJson;
                }

                break;

            case AccountAuthKind.ApiKey:
                ApplyApiKeyAuth(auth, credentials);
                break;

            case AccountAuthKind.AuthFile:
                preLaunchFiles[Path.Combine(claudeConfigDir, CredentialsFileName)] = auth.SecretBytes;
                preLaunchFiles[Path.Combine(claudeConfigDir, ClaudeStateFileName)] = s_onboardingSeedJson;
                break;

            case AccountAuthKind.ManagedProfileDirectory:
                environment["CLAUDE_CONFIG_DIR"] = ValidateAndCanonicalizeProfileDirectory(auth.ProfileDirectory);
                break;

            default:
                throw new ArgumentException($"Unsupported AccountAuthKind '{auth.Kind}' for Claude harness.", nameof(auth));
        }

        ApplyExtraAuthEnvironment(auth, environment);
    }

    private static void ApplyApiKeyAuth(AccountAuthMaterial auth, List<CredentialBinding> credentials)
    {
        if (auth.PreferFileDescriptor)
        {
            // Live-verified on claude 2.1.357: FD API key delivery works in normal mode only;
            // ValidateBareModeAuthCompatibility rejects combining it with --bare.
            credentials.Add(new CredentialBinding(
                "anthropic-api-key",
                "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR",
                CredentialDeliveryMode.FileDescriptor,
                auth.SecretBytes)
            {
                FallbackValueEnvVar = "ANTHROPIC_API_KEY",
            });
            return;
        }

        credentials.Add(new CredentialBinding(
            "anthropic-api-key",
            "ANTHROPIC_API_KEY",
            CredentialDeliveryMode.EnvironmentValue,
            auth.SecretBytes));
    }

    private static byte[] SerializeOAuthCredentials(ReadOnlySpan<byte> accessTokenUtf8)
    {
        using PooledBufferWriter buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("claudeAiOauth"u8);
            writer.WriteStartObject();
            writer.WriteString("accessToken"u8, accessTokenUtf8);
            writer.WriteString("refreshToken"u8, ""u8);
            writer.WriteNumber("expiresAt"u8, SyntheticOAuthExpiresAtUnixMs);
            writer.WritePropertyName("scopes"u8);
            writer.WriteStartArray();
            writer.WriteStringValue("user:inference"u8);
            writer.WriteStringValue("user:sessions:claude_code"u8);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Validates that <c>CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR</c> is never combined with <c>--bare</c> mode,
    /// where <c>claude 2.1.357</c> silently ignores file-descriptor API-key delivery.
    /// </summary>
    /// <param name="arguments">Planned Claude CLI launch arguments.</param>
    /// <param name="environment">Planned child environment variables.</param>
    /// <param name="credentials">Planned credential bindings.</param>
    /// <exception cref="InvalidOperationException">Thrown when <c>--bare</c> is combined with FD API-key delivery.</exception>
    public static void ValidateBareModeAuthCompatibility(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<CredentialBinding> credentials)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(credentials);

        bool usesBareMode = false;
        foreach (string arg in arguments)
        {
            if (string.Equals(arg, "--bare", StringComparison.Ordinal))
            {
                usesBareMode = true;
                break;
            }
        }

        if (!usesBareMode)
        {
            return;
        }

        bool hasFdApiKey = environment.ContainsKey("CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR");
        if (!hasFdApiKey)
        {
            foreach (CredentialBinding binding in credentials)
            {
                if (binding.Mode == CredentialDeliveryMode.FileDescriptor
                    && string.Equals(binding.TargetEnvVar, "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR", StringComparison.Ordinal))
                {
                    hasFdApiKey = true;
                    break;
                }
            }
        }

        if (hasFdApiKey)
        {
            throw new InvalidOperationException(
                "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR cannot be combined with --bare (claude 2.1.357 silently ignores FD API-key delivery in --bare mode).");
        }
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
            candidates.Add(Path.Combine(hostHome, ".local", "bin", DefaultExecutableName));
        }

        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/opt/homebrew/bin/claude");
            candidates.Add("/usr/local/bin/claude");
        }

        return [.. candidates];
    }

    private static string? StageSettingsFile(
        string claudeConfigDir,
        ClaudeSettingsSpec? defaultSettings,
        string? overrideSettingsJson,
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles)
    {
        string? baseJson = defaultSettings is not null
            ? ClaudeSettingsBuilder.BuildJson(defaultSettings)
            : null;

        string? resolvedJson;
        if (overrideSettingsJson is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(overrideSettingsJson);
            resolvedJson = baseJson is not null
                ? ClaudeSettingsBuilder.MergeJson(baseJson, overrideSettingsJson)
                : ClaudeSettingsBuilder.ValidateAndNormalizeObjectJson(overrideSettingsJson, nameof(overrideSettingsJson));
        }
        else
        {
            resolvedJson = string.Equals(baseJson, "{}", StringComparison.Ordinal) ? null : baseJson;
        }

        if (resolvedJson is null)
        {
            return null;
        }

        string settingsPath = Path.Combine(claudeConfigDir, SettingsFileName);
        preLaunchFiles[settingsPath] = Encoding.UTF8.GetBytes(resolvedJson);
        return settingsPath;
    }

    private static List<string> BuildArguments(
        HarnessStartSpec spec,
        string mcpConfigPath,
        string systemPromptPath,
        string? settingsPath,
        ClaudeHarnessDriverOptions options)
    {
        // Note: Pure skills live under $CLAUDE_CONFIG_DIR/skills — never pass --plugin-dir or --session-mirror.
        List<string> args =
        [
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--setting-sources", "",
            "--strict-mcp-config",
            "--mcp-config", mcpConfigPath,
            "--system-prompt-file", systemPromptPath,
            "--permission-prompt-tool", "stdio",
        ];

        if (settingsPath is not null)
        {
            args.Add("--settings");
            args.Add(settingsPath);
        }

        AddModeArguments(args, spec);
        AddOptionalRuntimeArguments(args, spec, options);

        AddToolListFlag(args, "--allowedTools", spec.AllowedTools);
        IReadOnlyList<string> disallowedTools = spec.DisableBackgroundTasks
            ? [.. spec.DisallowedTools, .. s_backgroundTaskTools]
            : spec.DisallowedTools;
        AddToolListFlag(args, "--disallowedTools", disallowedTools);

        return args;
    }

    private static void AddOptionalRuntimeArguments(
        List<string> args,
        HarnessStartSpec spec,
        ClaudeHarnessDriverOptions options)
    {
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.Add("--model");
            args.Add(spec.Model);
        }

        if (!string.IsNullOrWhiteSpace(spec.FallbackModel)
            && !string.Equals(spec.FallbackModel, spec.Model, StringComparison.Ordinal))
        {
            args.Add("--fallback-model");
            args.Add(spec.FallbackModel);
        }

        if (spec.Effort is { } effort)
        {
            args.Add("--effort");
            args.Add(FormatReasoningEffort(effort));
        }

        AddLimitAndSchemaArguments(args, spec);
        AddDriverOptionArguments(args, options);
    }

    private static void AddLimitAndSchemaArguments(List<string> args, HarnessStartSpec spec)
    {
        if (spec.MaxStepsPerTurn is { } maxStepsPerTurn)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxStepsPerTurn, 0, nameof(spec));
            args.Add("--max-turns");
            args.Add(maxStepsPerTurn.ToString(CultureInfo.InvariantCulture));
        }

        if (spec.MaxBudgetUsd is { } maxBudgetUsd)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBudgetUsd, 0m, nameof(spec));
            args.Add("--max-budget-usd");
            args.Add(maxBudgetUsd.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(spec.OutputJsonSchema))
        {
            args.Add("--json-schema");
            args.Add(spec.OutputJsonSchema);
        }

        if (spec.DisableBuiltInTools)
        {
            args.Add("--tools");
            args.Add(string.Empty);
        }
        else if (spec.AllowedBuiltInTools is { } subset)
        {
            args.Add("--tools");
            args.Add(subset.Count == 0 ? string.Empty : string.Join(',', NormalizeToolNames(subset)));
        }
    }

    private static void AddDriverOptionArguments(List<string> args, ClaudeHarnessDriverOptions options)
    {
        if (options.IncludeHookEvents)
        {
            args.Add("--include-hook-events");
        }

        if (options.ForwardSubagentText)
        {
            args.Add("--forward-subagent-text");
        }
    }

    private static void AddModeArguments(List<string> args, HarnessStartSpec spec)
    {
        switch (spec.Mode)
        {
            case StartMode.New:
                args.Add("--session-id");
                args.Add(spec.VendorSessionId);
                break;

            case StartMode.Resume:
                args.Add("--resume");
                args.Add(spec.VendorSessionId);
                if (spec.AllowAccountSwitchOnResume)
                {
                    args.Add("--allow-account-switch");
                }

                break;

            case StartMode.Fork:
                args.Add("--resume");
                args.Add(spec.SourceVendorSessionId!);
                args.Add("--fork-session");
                break;

            default:
                throw new ArgumentException($"Unsupported StartMode '{spec.Mode}'.", nameof(spec));
        }
    }

    private static void AddToolListFlag(List<string> args, string flagName, IReadOnlyList<string> tools)
    {
        if (tools.Count == 0)
        {
            return;
        }

        string[] normalized = NormalizeToolNames(tools);
        if (normalized.Length > 0)
        {
            args.Add(flagName);
            args.Add(string.Join(',', normalized));
        }
    }

    private static string[] NormalizeToolNames(IReadOnlyList<string> tools) =>
        [.. tools
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static t => t, StringComparer.Ordinal)];

    private static ReadOnlyMemory<byte> SerializeMcpConfig(IReadOnlyList<McpServerConfig> mcpServers)
    {
        using PooledBufferWriter buffer = new(256);
        using Utf8JsonWriter writer = new(buffer);

        writer.WriteStartObject();
        writer.WritePropertyName("mcpServers"u8);
        writer.WriteStartObject();

        HashSet<string> seenNames = new(StringComparer.Ordinal);
        McpServerConfig[] sorted = [.. mcpServers.OrderBy(static s => s.Name, StringComparer.Ordinal)];

        foreach (McpServerConfig server in sorted)
        {
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                throw new ArgumentException("MCP server Name must not be empty or whitespace.", nameof(mcpServers));
            }

            if (!seenNames.Add(server.Name))
            {
                throw new ArgumentException($"Duplicate MCP server name '{server.Name}'.", nameof(mcpServers));
            }

            WriteMcpServerEntry(writer, server);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteMcpServerEntry(Utf8JsonWriter writer, McpServerConfig server)
    {
        writer.WritePropertyName(server.Name);
        writer.WriteStartObject();

        switch (server.Transport)
        {
            case McpTransportKind.Stdio:
                WriteStdioMcpEntry(writer, server);
                break;

            case McpTransportKind.StreamableHttp:
                WriteEndpointMcpEntry(writer, server, "http"u8, "HTTP");
                break;

            case McpTransportKind.LegacySse:
                WriteEndpointMcpEntry(writer, server, "sse"u8, "SSE");
                break;

            default:
                throw new ArgumentException(
                    $"Unsupported MCP transport '{server.Transport}' for server '{server.Name}'.",
                    nameof(server));
        }

        if (server.AlwaysLoad)
        {
            writer.WriteBoolean("alwaysLoad"u8, true);
        }

        writer.WriteEndObject();
    }

    private static void WriteStdioMcpEntry(Utf8JsonWriter writer, McpServerConfig server)
    {
        if (string.IsNullOrWhiteSpace(server.Command))
        {
            throw new ArgumentException(
                $"Stdio MCP server '{server.Name}' requires a non-empty Command.",
                nameof(server));
        }

        writer.WriteString("type"u8, "stdio"u8);
        writer.WriteString("command"u8, server.Command);
        writer.WritePropertyName("args"u8);
        writer.WriteStartArray();
        foreach (string arg in server.Args)
        {
            writer.WriteStringValue(arg);
        }

        writer.WriteEndArray();
        WriteSortedStringMap(writer, "env"u8, server.Env);
    }

    private static void WriteEndpointMcpEntry(
        Utf8JsonWriter writer,
        McpServerConfig server,
        ReadOnlySpan<byte> typeUtf8,
        string label)
    {
        if (server.Endpoint is null)
        {
            throw new ArgumentException(
                $"{label} MCP server '{server.Name}' requires an Endpoint URI.",
                nameof(server));
        }

        writer.WriteString("type"u8, typeUtf8);
        writer.WriteString("url"u8, server.Endpoint.AbsoluteUri);
        WriteSortedStringMap(writer, "headers"u8, server.Headers);
    }

    private static void WriteSortedStringMap(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> propertyName,
        IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        writer.WritePropertyName(propertyName);
        writer.WriteStartObject();
        foreach (KeyValuePair<string, string> kvp in values.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            writer.WriteString(kvp.Key, kvp.Value);
        }

        writer.WriteEndObject();
    }
}
