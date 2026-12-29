using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Configuration used to create a new agent session.
/// </summary>
public sealed record AgentSessionOptions
{
    /// <summary>Gets an optional caller-supplied session identifier.</summary>
    public SessionId? SessionId { get; init; }

    /// <summary>Gets an optional owning root run identifier.</summary>
    public RunId? RunId { get; init; }

    /// <summary>Gets the canonical agent package slug (for example <c>"dotnet-expert"</c>).</summary>
    public string? Agent { get; init; }

    /// <summary>Gets an optional provider override allowing one-field switching across harnesses.</summary>
    public AgentProviderId? ProviderOverride { get; init; }

    /// <summary>Gets an optional model override.</summary>
    public string? ModelOverride { get; init; }

    /// <summary>Gets an optional reasoning effort override.</summary>
    public ReasoningEffort? EffortOverride { get; init; }

    /// <summary>Gets the target repository working directory.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets an optional system prompt override when not resolving a registered agent package.</summary>
    public string? SystemPromptOverride { get; init; }

    /// <summary>Gets an optional sticky provider account identifier.</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>Gets a value indicating whether resuming this session may switch to a different account slot.</summary>
    public bool AllowAccountSwitchOnResume { get; init; }

    /// <summary>Gets a value indicating whether quota/auth failures before any output may fail over to another account.</summary>
    public bool AllowPreOutputAccountFailover { get; init; }

    /// <summary>Gets an optional idle duration before automatically sleeping the CLI process (0 MB RAM).</summary>
    public TimeSpan? IdleSleepTimeout { get; init; }

    /// <summary>Gets an optional structured output JSON schema override.</summary>
    public string? OutputJsonSchema { get; init; }

    /// <summary>Gets an optional USD spending cap for the session lifetime.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>Gets an optional per-turn / per-process USD spending cap (does not terminate the session across subsequent turns).</summary>
    public decimal? MaxCostPerTurnUsd { get; init; }

    /// <summary>Gets an optional maximum turn count for the session.</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Gets an optional parent session identifier when created via delegation.</summary>
    public SessionId? ParentSessionId { get; init; }

    /// <summary>Gets an optional session depth in a delegated run tree.</summary>
    public int Depth { get; init; }

    /// <summary>Gets an optional fallback model identifier for providers that support fallback routing.</summary>
    public string? FallbackModel { get; init; }

    /// <summary>Gets an optional maximum number of internal model/tool steps permitted within a single turn.</summary>
    public int? MaxStepsPerTurn { get; init; }

    /// <summary>Gets a value indicating whether built-in provider tools are disabled for this session.</summary>
    public bool DisableBuiltInTools { get; init; }

    /// <summary>Gets optional rooted directories appended to the child process <c>PATH</c>.</summary>
    public IReadOnlyList<string> AdditionalPathDirectories { get; init; } = [];

    /// <summary>Gets optional non-secret environment variables overlaid onto the isolated child environment.</summary>
    public IReadOnlyDictionary<string, string> ExtraEnvironment { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether in-harness background tasks are disabled for deterministic turns.</summary>
    public bool DisableBackgroundTasks { get; init; } = true;

    /// <summary>Gets an optional maximum idle hold duration while in-harness background tasks remain active.</summary>
    public TimeSpan? BackgroundTaskHoldTimeout { get; init; }

    /// <summary>Gets an optional post-completion grace window waiting for an autonomous follow-up turn after background tasks reach zero.</summary>
    public TimeSpan? AutonomousTurnGraceWindow { get; init; }

    /// <summary>Gets optional provider-keyed settings JSON payloads staged only when the matching provider is active.</summary>
    public IReadOnlyDictionary<AgentProviderId, string>? ProviderOptionsJson { get; init; }

    /// <summary>Gets optional caller-defined key-value metadata associated with the session.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
