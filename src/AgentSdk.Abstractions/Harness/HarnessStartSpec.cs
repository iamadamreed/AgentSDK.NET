using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Inputs used by an <see cref="IHarnessDriver"/> to plan and open a session process.
/// </summary>
/// <remarks>
/// <see cref="SystemPromptSnapshot"/> is frozen at session creation to preserve prompt-cache prefixes across turns and forks.
/// <see cref="WorkingDirectory"/>, <see cref="ConfigDirectory"/>, and <see cref="TempDirectory"/> must be rooted absolute paths;
/// drivers isolate provider state inside <see cref="ConfigDirectory"/> rather than reading the host user's home directory.
/// </remarks>
public sealed record HarnessStartSpec
{
    /// <summary>Gets the SDK session identifier.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Gets the provider-native session identifier.</summary>
    public required string VendorSessionId { get; init; }

    /// <summary>Gets the parent vendor session identifier when <see cref="Mode"/> is <see cref="StartMode.Fork"/>.</summary>
    public string? SourceVendorSessionId { get; init; }

    /// <summary>Gets the session start mode.</summary>
    public required StartMode Mode { get; init; }

    /// <summary>Gets the monotonic agent process epoch.</summary>
    public required ulong AgentEpoch { get; init; }

    /// <summary>Gets a value indicating whether this open reattaches to an already-running process.</summary>
    public bool IsReattach { get; init; }

    /// <summary>Gets the target repository working directory.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets the isolated per-session configuration root directory.</summary>
    public required string ConfigDirectory { get; init; }

    /// <summary>Gets the isolated temporary directory.</summary>
    public required string TempDirectory { get; init; }

    /// <summary>Gets the optional provider model identifier.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the optional reasoning effort override.</summary>
    public ReasoningEffort? Effort { get; init; }

    /// <summary>Gets the frozen verbatim system prompt snapshot for cache stability.</summary>
    public required string SystemPromptSnapshot { get; init; }

    /// <summary>Gets the optional isolated capability bundle materialized outside the target repository.</summary>
    public MaterializedBundle? Bundle { get; init; }

    /// <summary>Gets a value indicating whether in-harness background tasks are disabled for deterministic turns.</summary>
    public bool DisableBackgroundTasks { get; init; } = true;

    /// <summary>Gets provider-native tool names explicitly allowed at launch.</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>Gets provider-native tool names explicitly disallowed at launch.</summary>
    public IReadOnlyList<string> DisallowedTools { get; init; } = [];

    /// <summary>Gets resolved MCP servers attached to the session.</summary>
    public IReadOnlyList<McpServerConfig> McpServers { get; init; } = [];

    /// <summary>Gets the optional structured output JSON schema string.</summary>
    public string? OutputJsonSchema { get; init; }

    /// <summary>Gets the optional sticky account slot identifier.</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>Gets the optional resolved account authentication material for launch or resume.</summary>
    public AccountAuthMaterial? AccountAuth { get; init; }

    /// <summary>Gets a value indicating whether resuming a session may switch to a different account slot.</summary>
    public bool AllowAccountSwitchOnResume { get; init; }

    /// <summary>Gets an optional fallback model identifier passed to providers that support fallback routing.</summary>
    public string? FallbackModel { get; init; }

    /// <summary>Gets an optional maximum number of internal model/tool steps permitted within a single turn.</summary>
    public int? MaxStepsPerTurn { get; init; }

    /// <summary>Gets an optional launch-time USD budget cap passed directly to supporting providers.</summary>
    public decimal? MaxBudgetUsd { get; init; }

    /// <summary>Gets a value indicating whether built-in provider tools are stripped/denied for this session.</summary>
    public bool DisableBuiltInTools { get; init; }

    /// <summary>
    /// Gets an optional compiled subset of built-in provider tool names to keep exposed in the schema
    /// (for example read-only personas), or <c>null</c> to use the provider default tool set.
    /// </summary>
    public IReadOnlyList<string>? AllowedBuiltInTools { get; init; }

    /// <summary>Gets optional rooted directories appended to the child process <c>PATH</c> alongside system directories.</summary>
    public IReadOnlyList<string> AdditionalPathDirectories { get; init; } = [];

    /// <summary>Gets optional non-secret environment variables overlaid onto the isolated child environment.</summary>
    public IReadOnlyDictionary<string, string> ExtraEnvironment { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets optional provider-specific settings JSON resolved for the active provider.</summary>
    public string? ProviderOptionsJson { get; init; }
}
