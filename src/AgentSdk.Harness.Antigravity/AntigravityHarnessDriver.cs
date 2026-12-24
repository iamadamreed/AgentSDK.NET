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
/// Launches with <c>acp --stdio --disable-telemetry --app-data-dir antigravity-cli --gemini-dir .gemini</c>.
/// </remarks>
public sealed class AntigravityHarnessDriver : AcpHarnessDriverBase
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
        SupportsConcurrentOAuthAccounts = false,
    };

    private static readonly string[] s_launchArguments =
    [
        "acp",
        "--stdio",
        "--disable-telemetry",
        "--app-data-dir",
        "antigravity-cli",
        "--gemini-dir",
        ".gemini",
    ];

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
        string homeDir = Path.Combine(spec.ConfigDirectory, "home");

        Dictionary<string, string> environment = new(cleanEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
        };

        ScrubAuthEnvironment(environment);

        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(StringComparer.Ordinal);
        List<CredentialBinding> credentials = [];
        string effectiveHomeDir = homeDir;

        if (spec.AccountAuth is { } auth)
        {
            effectiveHomeDir = ApplyAccountAuth(auth, homeDir, environment, preLaunchFiles, credentials);
        }

        // Antigravity resolves mcp_config.json relative to HOME.
        string mcpConfigPath = Path.Combine(effectiveHomeDir, ".gemini", "config", McpConfigFileName);
        preLaunchFiles[mcpConfigPath] = SerializeMcpConfig(spec.McpServers);

        return new AgentLaunchPlan
        {
            ExecutablePath = executablePath,
            Arguments = s_launchArguments,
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
                string tokenPath = Path.Combine(homeDir, ".gemini", "antigravity-cli", "antigravity-oauth-token");
                preLaunchFiles[tokenPath] = auth.SecretBytes;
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
