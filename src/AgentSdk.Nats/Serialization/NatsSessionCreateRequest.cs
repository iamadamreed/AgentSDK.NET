using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Flat, AOT-friendly RPC request payload for creating or re-opening a distributed session,
/// forwarding all <c>AgentSessionOptions</c> fields across the worker boundary.
/// </summary>
public sealed record NatsSessionCreateRequest
{
    /// <summary>Gets an optional explicit session identifier.</summary>
    public string? SessionId { get; init; }

    /// <summary>Gets an optional owning root run identifier.</summary>
    public string? RunId { get; init; }

    /// <summary>Gets an optional canonical agent slug.</summary>
    public string? AgentSlug { get; init; }

    /// <summary>Gets an optional preferred harness provider identifier.</summary>
    public string? PreferredProvider { get; init; }

    /// <summary>Gets an optional model override.</summary>
    public string? ModelOverride { get; init; }

    /// <summary>Gets an optional reasoning effort override.</summary>
    public ReasoningEffort? EffortOverride { get; init; }

    /// <summary>Gets an optional workspace working directory path.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets an optional system prompt override.</summary>
    public string? SystemPromptOverride { get; init; }

    /// <summary>Gets an optional preferred sticky account identifier.</summary>
    public string? PreferredAccountId { get; init; }

    /// <summary>Gets a value indicating whether resuming this session may switch to a different account slot.</summary>
    public bool AllowAccountSwitchOnResume { get; init; }

    /// <summary>Gets a value indicating whether pre-output quota/auth failures may fail over to another account.</summary>
    public bool AllowPreOutputAccountFailover { get; init; }

    /// <summary>Gets an optional idle duration before automatically sleeping the CLI process.</summary>
    public TimeSpan? IdleSleepTimeout { get; init; }

    /// <summary>Gets an optional structured output JSON schema override.</summary>
    public string? OutputJsonSchema { get; init; }

    /// <summary>Gets an optional USD spending cap for the session.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>Gets an optional maximum turn count for the session.</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Gets an optional parent session identifier when created via delegation.</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>Gets the session depth in a delegated run tree.</summary>
    public int Depth { get; init; }

    /// <summary>Gets an optional initiating client identifier.</summary>
    public string? ClientId { get; init; }

    /// <summary>Gets optional key-value metadata associated with the session.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
