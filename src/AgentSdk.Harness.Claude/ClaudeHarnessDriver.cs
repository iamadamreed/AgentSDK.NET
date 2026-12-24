using System.Buffers;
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
/// <c>--plugin-dir</c>. Launches disable nonessential traffic, telemetry, auto-updates, and claude.ai MCP servers,
/// and set <c>CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1</c> when <see cref="HarnessStartSpec.DisableBackgroundTasks"/> is enabled.
/// </para>
/// </remarks>
public sealed class ClaudeHarnessDriver : HarnessDriverBase
{
    private const string DefaultExecutableName = "claude";
    private const string SystemPromptFileName = "system-prompt.txt";
    private const string McpConfigFileName = "mcp-config.json";
    private const string CredentialsFileName = ".credentials.json";
    private const string ClaudeStateFileName = ".claude.json";
    private const long SyntheticOAuthExpiresAtUnixMs = 4_102_444_800_000L;

    private static readonly string[] s_authEnvVars =
    [
        "ANTHROPIC_API_KEY",
        "ANTHROPIC_AUTH_TOKEN",
        "CLAUDE_CODE_OAUTH_TOKEN",
        "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR",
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
        SupportsWarmMultiTurn: true);

    private readonly string? _executablePathOverride;
    private readonly string? _hostSearchPath;
    private readonly string[] _candidatePaths;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="ClaudeHarnessDriver"/>.
    /// </summary>
    /// <param name="executablePath">Optional explicit path or command name overriding <c>claude</c> lookup.</param>
    /// <param name="timeProvider">Optional time provider used for synthetic exit event timestamps.</param>
    public ClaudeHarnessDriver(string? executablePath = null, TimeProvider? timeProvider = null)
    {
        if (executablePath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        }

        _executablePathOverride = executablePath;
        _hostSearchPath = Environment.GetEnvironmentVariable("PATH");
        _candidatePaths = BuildCandidatePaths(Environment.GetEnvironmentVariable("HOME"));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public override AgentProviderId ProviderId => AgentProviderId.Claude;

    /// <inheritdoc />
    public override AgentCapabilities StaticCapabilities => Capabilities;

    /// <inheritdoc />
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
        // Canonicalize to avoid macOS Keychain path-hash drift from trailing separators.
        string claudeConfigDir = CanonicalizeDirectoryPath(Path.Combine(spec.ConfigDirectory, "claude"));
        string systemPromptPath = Path.Combine(claudeConfigDir, SystemPromptFileName);
        string mcpConfigPath = Path.Combine(claudeConfigDir, McpConfigFileName);

        Dictionary<string, string> environment = new(cleanEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
            ["CLAUDE_CONFIG_DIR"] = claudeConfigDir,
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
            ["DISABLE_TELEMETRY"] = "1",
            ["DISABLE_AUTOUPDATER"] = "1",
            ["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false",
        };

        if (spec.DisableBackgroundTasks)
        {
            environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"] = "1";
        }

        ScrubAuthEnvironment(environment);

        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(StringComparer.Ordinal)
        {
            [systemPromptPath] = Encoding.UTF8.GetBytes(spec.SystemPromptSnapshot ?? string.Empty),
            [mcpConfigPath] = SerializeMcpConfig(spec.McpServers),
        };

        List<CredentialBinding> credentials = [];
        if (spec.AccountAuth is { } auth)
        {
            ApplyAccountAuth(auth, claudeConfigDir, environment, preLaunchFiles, credentials);
        }

        IReadOnlyList<string> arguments = BuildArguments(spec, mcpConfigPath, systemPromptPath);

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
            candidates.Add(Path.Combine(hostHome, ".local", "bin", DefaultExecutableName));
        }

        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/opt/homebrew/bin/claude");
            candidates.Add("/usr/local/bin/claude");
        }

        return [.. candidates];
    }

    private static string CanonicalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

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

        return CanonicalizeDirectoryPath(profileDirectory);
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
                credentials.Add(new CredentialBinding(
                    "anthropic-api-key",
                    "ANTHROPIC_API_KEY",
                    CredentialDeliveryMode.EnvironmentValue,
                    auth.SecretBytes));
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

        if (auth.ExtraEnvironment is { Count: > 0 } extraEnvironment)
        {
            foreach (KeyValuePair<string, string> kvp in extraEnvironment)
            {
                environment[kvp.Key] = kvp.Value;
            }
        }
    }

    private static byte[] SerializeOAuthCredentials(ReadOnlySpan<byte> accessTokenUtf8)
    {
        ArrayBufferWriter<byte> buffer = new();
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

        return buffer.WrittenMemory.ToArray();
    }

    private static List<string> BuildArguments(
        HarnessStartSpec spec,
        string mcpConfigPath,
        string systemPromptPath)
    {
        // Note: Pure skills live under $CLAUDE_CONFIG_DIR/skills — never pass --plugin-dir.
        List<string> args =
        [
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--strict-mcp-config",
            "--mcp-config", mcpConfigPath,
            "--system-prompt-file", systemPromptPath,
            "--permission-prompt-tool", "stdio",
        ];

        AddModeArguments(args, spec);

        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.Add("--model");
            args.Add(spec.Model);
        }

        if (spec.Effort is { } effort)
        {
            args.Add("--effort");
            args.Add(MapEffort(effort));
        }

        if (!string.IsNullOrWhiteSpace(spec.OutputJsonSchema))
        {
            args.Add("--json-schema");
            args.Add(spec.OutputJsonSchema);
        }

        AddToolListFlag(args, "--allowedTools", spec.AllowedTools);
        AddToolListFlag(args, "--disallowedTools", spec.DisallowedTools);

        return args;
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

        string[] normalized = [.. tools
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static t => t, StringComparer.Ordinal)];

        if (normalized.Length > 0)
        {
            args.Add(flagName);
            args.Add(string.Join(',', normalized));
        }
    }

    private static string MapEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unsupported reasoning effort level."),
    };

    private static ReadOnlyMemory<byte> SerializeMcpConfig(IReadOnlyList<McpServerConfig> mcpServers)
    {
        ArrayBufferWriter<byte> buffer = new();
        using Utf8JsonWriter writer = new(buffer);

        writer.WriteStartObject();
        writer.WritePropertyName("mcpServers");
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

        return buffer.WrittenMemory.ToArray();
    }

    private static void WriteMcpServerEntry(Utf8JsonWriter writer, McpServerConfig server)
    {
        writer.WritePropertyName(server.Name);
        writer.WriteStartObject();

        switch (server.Transport)
        {
            case McpTransportKind.Stdio:
                if (string.IsNullOrWhiteSpace(server.Command))
                {
                    throw new ArgumentException(
                        $"Stdio MCP server '{server.Name}' requires a non-empty Command.",
                        nameof(server));
                }

                writer.WriteString("type", "stdio");
                writer.WriteString("command", server.Command);
                writer.WritePropertyName("args");
                writer.WriteStartArray();
                foreach (string arg in server.Args)
                {
                    writer.WriteStringValue(arg);
                }

                writer.WriteEndArray();
                WriteSortedStringMap(writer, "env", server.Env);
                break;

            case McpTransportKind.StreamableHttp:
                if (server.Endpoint is null)
                {
                    throw new ArgumentException(
                        $"HTTP MCP server '{server.Name}' requires an Endpoint URI.",
                        nameof(server));
                }

                writer.WriteString("type", "http");
                writer.WriteString("url", server.Endpoint.AbsoluteUri);
                WriteSortedStringMap(writer, "headers", server.Headers);
                break;

            case McpTransportKind.LegacySse:
                if (server.Endpoint is null)
                {
                    throw new ArgumentException(
                        $"SSE MCP server '{server.Name}' requires an Endpoint URI.",
                        nameof(server));
                }

                writer.WriteString("type", "sse");
                writer.WriteString("url", server.Endpoint.AbsoluteUri);
                WriteSortedStringMap(writer, "headers", server.Headers);
                break;

            default:
                throw new ArgumentException(
                    $"Unsupported MCP transport '{server.Transport}' for server '{server.Name}'.",
                    nameof(server));
        }

        writer.WriteEndObject();
    }

    private static void WriteSortedStringMap(
        Utf8JsonWriter writer,
        string propertyName,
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
