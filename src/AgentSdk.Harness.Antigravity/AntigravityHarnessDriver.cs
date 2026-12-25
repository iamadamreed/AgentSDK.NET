using System.Buffers;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Harness.Acp;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Antigravity;

/// <summary>
/// Harness driver for Antigravity (<c>agy acp</c>) speaking ACP v1 JSON-RPC 2.0 over stdio.
/// </summary>
/// <remarks>
/// Isolates <c>HOME</c> under <see cref="HarnessStartSpec.ConfigDirectory"/> and stages MCP servers at the
/// <c>HOME</c>-relative path <c>.gemini/config/mcp_config.json</c>. Only Streamable HTTP MCP servers are supported;
/// stdio and legacy SSE transports are rejected with <see cref="CapabilityNotSupportedException"/>.
/// Launches with <c>acp --stdio --disable-telemetry --app-data-dir antigravity-cli --gemini-dir &lt;absolute HOME/.gemini&gt;</c>
/// and forces isolated file-based OAuth storage via <c>AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1</c>.
/// </remarks>
public sealed class AntigravityHarnessDriver : AcpHarnessDriverBase, IHarnessDriver
{
    private const string DefaultExecutableName = "agy";
    private const string McpConfigFileName = "mcp_config.json";

    internal static readonly AgentCapabilities Capabilities = new(
        SupportsResume: true,
        SupportsFork: true,
        SupportsStructuredOutput: false,
        SupportsImages: true,
        SupportsAudio: true,
        SupportsReasoningEffort: true,
        SupportsHttpMcp: true,
        SupportsStdioMcp: false,
        SupportsWarmMultiTurn: true)
    {
        SupportsConcurrentOAuthAccounts = true,
    };

    private const string ForceFileTokenStorageEnvVar = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";
    private const string UnifiedSessionMarkerFileName = "antigravity-unified-session";
    private const string LegacyTokenFileName = "antigravity-oauth-token";
    private const string UnifiedTokenFileName = "antigravity-oauth-token-unified";

    private static readonly string[] s_authEnvVars =
    [
        "GEMINI_API_KEY",
        "AGY_ADC_AUTH",
    ];

    private static readonly JsonWriterOptions s_jsonWriterOptions = new()
    {
        Indented = true,
    };

    private readonly string? _executablePathOverride;
    private readonly string? _hostSearchPath;
    private readonly string[] _candidatePaths;

    /// <summary>
    /// Initializes a new instance of the <see cref="AntigravityHarnessDriver"/> class.
    /// </summary>
    /// <param name="executablePath">Optional explicit path or command name overriding <c>agy</c> lookup.</param>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    public AntigravityHarnessDriver(string? executablePath = null, TimeProvider? timeProvider = null)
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
    public override AgentProviderId ProviderId => AgentProviderId.Antigravity;

    /// <inheritdoc />
    public override AgentCapabilities StaticCapabilities => Capabilities;

    /// <inheritdoc />
    void IHarnessDriver.StageForkSessionFiles(
        string sourceConfigDirectory,
        string targetConfigDirectory,
        string vendorSessionId) =>
        StageForkSessionFiles(sourceConfigDirectory, targetConfigDirectory, vendorSessionId);

    /// <inheritdoc />
    byte[]? IHarnessDriver.TryReadRefreshedAuthFile(
        string configDirectory,
        AccountAuthMaterial launchedAuth) =>
        TryReadRefreshedAuthFile(configDirectory, launchedAuth);

    /// <summary>
    /// Reads updated Antigravity OAuth token bytes written under <paramref name="configDirectory"/>
    /// during a process run when they differ from <paramref name="launchedAuth"/>.
    /// </summary>
    /// <param name="configDirectory">The isolated session config directory.</param>
    /// <param name="launchedAuth">The authentication material staged when the process launched.</param>
    public static byte[]? TryReadRefreshedAuthFile(string configDirectory, AccountAuthMaterial launchedAuth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        ArgumentNullException.ThrowIfNull(launchedAuth);

        if (launchedAuth.Kind != AccountAuthKind.AuthFile)
        {
            return null;
        }

        string homeDir = Path.Combine(Path.GetFullPath(configDirectory), "home");
        string cliDir = Path.Combine(homeDir, ".gemini", "antigravity-cli");
        string unifiedMarker = Path.Combine(homeDir, ".gemini", UnifiedSessionMarkerFileName);

        string[] candidates = File.Exists(unifiedMarker)
            ? [Path.Combine(cliDir, UnifiedTokenFileName), Path.Combine(cliDir, LegacyTokenFileName)]
            : [Path.Combine(cliDir, LegacyTokenFileName)];

        foreach (string path in candidates)
        {
            if (TryReadChangedJsonFile(path, launchedAuth.SecretBytes.Span) is { } updated)
            {
                return updated;
            }
        }

        return null;
    }

    private static byte[]? TryReadChangedJsonFile(string path, ReadOnlySpan<byte> originalBytes)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] current = File.ReadAllBytes(path);
        if (current.Length == 0 || current.AsSpan().SequenceEqual(originalBytes))
        {
            return null;
        }

        try
        {
            using JsonDocument _ = JsonDocument.Parse(current);
            return current;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies the minimal Antigravity conversation database needed to fork <paramref name="vendorSessionId"/>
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

        string sourceConversationsDir = Path.Combine(fullSource, "home", ".gemini", "antigravity-cli", "conversations");
        string sourceDbPath = Path.Combine(sourceConversationsDir, string.Concat(vendorSessionId, ".db"));
        if (!File.Exists(sourceDbPath))
        {
            return;
        }

        string targetConversationsDir = Path.Combine(fullTarget, "home", ".gemini", "antigravity-cli", "conversations");
        Directory.CreateDirectory(targetConversationsDir);
        CopyFileIfExists(sourceDbPath, Path.Combine(targetConversationsDir, string.Concat(vendorSessionId, ".db")));
        CopyFileIfExists(string.Concat(sourceDbPath, "-wal"), Path.Combine(targetConversationsDir, string.Concat(vendorSessionId, ".db-wal")));
        CopyFileIfExists(string.Concat(sourceDbPath, "-shm"), Path.Combine(targetConversationsDir, string.Concat(vendorSessionId, ".db-shm")));
    }

    private static void CopyFileIfExists(string sourcePath, string targetPath)
    {
        if (File.Exists(sourcePath))
        {
            File.Copy(sourcePath, targetPath, overwrite: true);
        }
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

    /// <inheritdoc />
    protected override bool SupportsStdioMcp => false;

    /// <inheritdoc />
    protected override bool SupportsLegacySseMcp => false;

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
        string homeDir = Path.GetFullPath(Path.Combine(spec.ConfigDirectory, "home"));

        Dictionary<string, string> environment = new(cleanEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
            [ForceFileTokenStorageEnvVar] = "1",
        };

        ScrubAuthEnvironment(environment);

        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(StringComparer.Ordinal);
        List<CredentialBinding> credentials = [];
        string effectiveHomeDir = homeDir;

        if (spec.AccountAuth is { } auth)
        {
            effectiveHomeDir = ApplyAccountAuth(auth, homeDir, environment, preLaunchFiles, credentials);
        }

        effectiveHomeDir = Path.GetFullPath(effectiveHomeDir);
        environment["HOME"] = effectiveHomeDir;
        environment[ForceFileTokenStorageEnvVar] = "1";

        string geminiDir = Path.Combine(effectiveHomeDir, ".gemini");
        string[] launchArguments =
        [
            "acp",
            "--stdio",
            "--disable-telemetry",
            "--app-data-dir",
            "antigravity-cli",
            "--gemini-dir",
            geminiDir,
        ];

        // Antigravity resolves mcp_config.json relative to HOME.
        string mcpConfigPath = Path.Combine(geminiDir, "config", McpConfigFileName);
        preLaunchFiles[mcpConfigPath] = SerializeMcpConfig(spec.McpServers);

        return new AgentLaunchPlan
        {
            ExecutablePath = executablePath,
            Arguments = launchArguments,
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
        IRuntimePermissionCallback permissionCallback) =>
        new AntigravityHarnessConnection(spec, rpc, permissionCallback, TimeProvider);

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

    private static string ApplyAccountAuth(
        AccountAuthMaterial auth,
        string homeDir,
        Dictionary<string, string> environment,
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles,
        List<CredentialBinding> credentials)
    {
        string effectiveHomeDir = homeDir;

        switch (auth.Kind)
        {
            case AccountAuthKind.ApiKey:
                credentials.Add(new CredentialBinding(
                    "gemini-api-key",
                    "GEMINI_API_KEY",
                    CredentialDeliveryMode.EnvironmentValue,
                    auth.SecretBytes));
                break;

            case AccountAuthKind.ApplicationDefaultCredentials:
                environment["AGY_ADC_AUTH"] = "true";
                break;

            case AccountAuthKind.AuthFile:
                StageOAuthTokenFiles(effectiveHomeDir, auth.SecretBytes, preLaunchFiles);
                break;

            case AccountAuthKind.ManagedProfileDirectory:
                effectiveHomeDir = ValidateAndCanonicalizeProfileDirectory(auth.ProfileDirectory);
                environment["HOME"] = effectiveHomeDir;
                break;

            default:
                throw new ArgumentException($"Unsupported AccountAuthKind '{auth.Kind}' for Antigravity harness.", nameof(auth));
        }

        if (auth.ExtraEnvironment is { Count: > 0 } extraEnvironment)
        {
            foreach (KeyValuePair<string, string> kvp in extraEnvironment)
            {
                environment[kvp.Key] = kvp.Value;
            }
        }

        return effectiveHomeDir;
    }

    private static void StageOAuthTokenFiles(
        string homeDir,
        ReadOnlyMemory<byte> secretBytes,
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles)
    {
        string geminiDir = Path.Combine(homeDir, ".gemini");
        string cliDir = Path.Combine(geminiDir, "antigravity-cli");
        preLaunchFiles[Path.Combine(cliDir, LegacyTokenFileName)] = secretBytes;

        if (IsUnifiedOAuthDocument(secretBytes))
        {
            preLaunchFiles[Path.Combine(cliDir, UnifiedTokenFileName)] = secretBytes;
            preLaunchFiles[Path.Combine(geminiDir, UnifiedSessionMarkerFileName)] = ReadOnlyMemory<byte>.Empty;
        }
    }

    private static bool IsUnifiedOAuthDocument(ReadOnlyMemory<byte> secretBytes)
    {
        if (secretBytes.IsEmpty)
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(secretBytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("unified", out JsonElement unified)
                && unified.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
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

    private static string[] BuildCandidatePaths(string? hostHome)
    {
        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(hostHome))
        {
            candidates.Add(Path.Combine(hostHome, ".local", "bin", DefaultExecutableName));
            candidates.Add(Path.Combine(hostHome, ".antigravity", "bin", DefaultExecutableName));
        }

        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/opt/homebrew/bin/agy");
            candidates.Add("/usr/local/bin/agy");
        }

        return [.. candidates];
    }

    private ReadOnlyMemory<byte> SerializeMcpConfig(IReadOnlyList<McpServerConfig> mcpServers)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, s_jsonWriterOptions))
        {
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
        }

        ReadOnlySpan<byte> written = buffer.WrittenSpan;
        byte[] result = new byte[written.Length + 1];
        written.CopyTo(result);
        result[^1] = (byte)'\n';
        return result;
    }

    private void WriteMcpServerEntry(Utf8JsonWriter writer, McpServerConfig server)
    {
        switch (server.Transport)
        {
            case McpTransportKind.StreamableHttp:
                if (server.Endpoint is null)
                {
                    throw new ArgumentException(
                        $"HTTP MCP server '{server.Name}' requires an Endpoint URI.",
                        nameof(server));
                }

                writer.WritePropertyName(server.Name);
                writer.WriteStartObject();
                writer.WriteString("url"u8, server.Endpoint.ToString());
                if (server.Headers.Count > 0)
                {
                    writer.WritePropertyName("headers"u8);
                    writer.WriteStartObject();
                    foreach (KeyValuePair<string, string> kvp in server.Headers.OrderBy(static p => p.Key, StringComparer.Ordinal))
                    {
                        writer.WriteString(kvp.Key, kvp.Value);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                break;

            case McpTransportKind.Stdio:
                throw new CapabilityNotSupportedException(ProviderId, "mcp_stdio");

            case McpTransportKind.LegacySse:
                throw new CapabilityNotSupportedException(ProviderId, "mcp_sse");

            default:
                throw new ArgumentException(
                    $"Unsupported MCP transport '{server.Transport}' for server '{server.Name}'.",
                    nameof(server));
        }
    }
}
