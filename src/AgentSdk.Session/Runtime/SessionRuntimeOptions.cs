using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Pricing;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Storage;

namespace AgentSdk.Session.Runtime;

/// <summary>
/// Configuration bundle required to construct a <see cref="SessionRuntime"/> actor.
/// </summary>
public sealed record SessionRuntimeOptions
{
    /// <summary>Gets the initial immutable session snapshot.</summary>
    public required SessionSnapshot InitialSnapshot { get; init; }

    /// <summary>Gets the harness driver backing this session.</summary>
    public required IHarnessDriver Driver { get; init; }

    /// <summary>Gets the process host responsible for launching and signaling the agent CLI.</summary>
    public required IProcessHost ProcessHost { get; init; }

    /// <summary>Gets the durable session event journal.</summary>
    public required ISessionJournal Journal { get; init; }

    /// <summary>Gets the session snapshot registry.</summary>
    public required ISessionRegistry Registry { get; init; }

    /// <summary>Gets the compiled runtime permission policy callback.</summary>
    public required IPermissionPolicy PermissionPolicy { get; init; }

    /// <summary>Gets the working directory for agent execution.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets the isolated per-session configuration directory.</summary>
    public required string ConfigDirectory { get; init; }

    /// <summary>Gets the isolated per-session temporary directory.</summary>
    public required string TempDirectory { get; init; }

    /// <summary>Gets the frozen system prompt snapshot rendered at session creation.</summary>
    public required string SystemPromptSnapshot { get; init; }

    /// <summary>Gets the initial start mode when spawning the first process for this runtime.</summary>
    public StartMode InitialStartMode { get; init; } = StartMode.New;

    /// <summary>Gets the source vendor session identifier when <see cref="InitialStartMode"/> is <see cref="StartMode.Fork"/>.</summary>
    public string? SourceVendorSessionId { get; init; }

    /// <summary>Gets the parent's completed turn count when forked, used for prompt-cache regression checks.</summary>
    public int SourceCompletedTurns { get; init; }

    /// <summary>Gets the optional model override identifier.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the optional reasoning effort value.</summary>
    public ReasoningEffort? Effort { get; init; }

    /// <summary>Gets the optional sticky account identifier.</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>Gets the optional account credential store used to resolve auth material before launch.</summary>
    public IAccountCredentialStore? AccountCredentialStore { get; init; }

    /// <summary>Gets the optional single-flight OAuth refresh coordinator used to commit rotated auth files.</summary>
    public IOAuthRefreshCoordinator? OAuthRefreshCoordinator { get; init; }

    /// <summary>Gets the optional multi-account pool coordinating leases, quotas, and cooldowns.</summary>
    public IAccountPool? AccountPool { get; init; }

    /// <summary>Gets a value indicating whether resuming a parked session may switch to another account if the sticky account is unavailable.</summary>
    public bool AllowAccountSwitchOnResume { get; init; }

    /// <summary>Gets a value indicating whether a quota rejection emitted before any output may fail over to another account.</summary>
    public bool AllowPreOutputAccountFailover { get; init; }

    /// <summary>Gets the optional materialized session capability bundle.</summary>
    public MaterializedBundle? Bundle { get; init; }

    /// <summary>Gets a value indicating whether in-harness background tasks are disabled.</summary>
    public bool DisableBackgroundTasks { get; init; } = true;

    /// <summary>Gets the maximum idle hold duration while in-harness background tasks remain active.</summary>
    public TimeSpan BackgroundTaskHoldTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets the post-completion grace window waiting for an autonomous follow-up turn after background tasks reach zero.</summary>
    public TimeSpan AutonomousTurnGraceWindow { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the compiled allowed tool names passed to the harness driver.</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>Gets the compiled disallowed tool names passed to the harness driver.</summary>
    public IReadOnlyList<string> DisallowedTools { get; init; } = [];

    /// <summary>Gets the MCP server configurations attached to this session.</summary>
    public IReadOnlyList<McpServerConfig> McpServers { get; init; } = [];

    /// <summary>Gets the optional JSON schema for structured output.</summary>
    public string? OutputJsonSchema { get; init; }

    /// <summary>Gets the optional idle sleep timeout before exiting the warm CLI process.</summary>
    public TimeSpan? IdleSleepTimeout { get; init; }

    /// <summary>Gets the maximum time allowed to launch a process and complete its harness handshake.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the maximum duration without process I/O activity during a turn before the stall watchdog fires.</summary>
    public TimeSpan TurnStallTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets the default wall-clock timeout applied to turns when <see cref="SendOptions.Timeout"/> is omitted.</summary>
    public TimeSpan DefaultTurnTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>Gets the optional maximum total wall-clock lifetime of this session before graceful closure.</summary>
    public TimeSpan? MaxSessionLifetime { get; init; }

    /// <summary>Gets the optional maximum continuous uptime of a child process before graceful recycle or sleep.</summary>
    public TimeSpan? MaxProcessUptime { get; init; }

    /// <summary>Gets the timeout allowed for an in-flight permission evaluation callback before resuming stall checks.</summary>
    public TimeSpan PermissionEvaluationTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets the maximum buffered assistant response size per turn in characters/bytes.</summary>
    public int MaxTurnOutputBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Gets the maximum number of idempotent turn results retained in memory.</summary>
    public int MaxCachedTurnResults { get; init; } = 256;

    /// <summary>Gets the maximum number of admitted send keys retained in <see cref="SessionSnapshot.AdmittedSendKeys"/>.</summary>
    public int MaxAdmittedSendKeys { get; init; } = SessionFold.DefaultMaxAdmittedSendKeys;

    /// <summary>Gets the optional model pricing catalog used for token-first cost calculation; defaults to <see cref="DefaultModelPricingCatalog.Instance"/>.</summary>
    public IModelPricingCatalog? PricingCatalog { get; init; }

    /// <summary>Gets a value indicating whether provider-reported <c>EstimatedCostUsd</c> values on turn-total usage events are treated as cumulative per agent epoch.</summary>
    public bool TreatProcessCostAsCumulative { get; init; }

    /// <summary>Gets the optional time-to-live for answering a pending external interaction before answers are rejected as expired.</summary>
    public TimeSpan? InteractionAnswerTtl { get; init; }

    /// <summary>Gets the configured worker host epoch stamped onto events emitted by this runtime when greater than zero.</summary>
    public ulong WorkerEpoch { get; init; }

    /// <summary>Gets the optional crash-loop circuit breaker protecting session and provider process launches.</summary>
    public ICrashLoopBreaker? CrashLoopBreaker { get; init; }

    /// <summary>Gets the optional host admission controller gating supervised process launches.</summary>
    public IHostAdmissionController? AdmissionController { get; init; }

    /// <summary>Gets the optional portable session checkpoint store used on sleep export and cross-host wake restore.</summary>
    public ISessionCheckpointStore? CheckpointStore { get; init; }

    /// <summary>Gets the optional maximum completed turns budget.</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Gets the optional maximum USD spend budget.</summary>
    public decimal? MaxCostUsd { get; init; }

    /// <summary>Gets an optional per-turn / per-process USD spending cap (does not terminate the session across subsequent turns).</summary>
    public decimal? MaxCostPerTurnUsd { get; init; }

    /// <summary>Gets an optional compiled subset of built-in provider tool names to keep exposed in the schema.</summary>
    public IReadOnlyList<string>? AllowedBuiltInTools { get; init; }

    /// <summary>Gets an optional fallback model identifier forwarded to supporting harness drivers.</summary>
    public string? FallbackModel { get; init; }

    /// <summary>Gets an optional maximum number of internal model/tool steps permitted within a single turn.</summary>
    public int? MaxStepsPerTurn { get; init; }

    /// <summary>Gets a value indicating whether built-in provider tools are stripped/denied for this session.</summary>
    public bool DisableBuiltInTools { get; init; }

    /// <summary>Gets optional rooted directories appended to the child process <c>PATH</c>.</summary>
    public IReadOnlyList<string> AdditionalPathDirectories { get; init; } = [];

    /// <summary>Gets optional non-secret environment variables overlaid onto the isolated child environment.</summary>
    public IReadOnlyDictionary<string, string> ExtraEnvironment { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets optional provider-specific options JSON resolved for the active provider.</summary>
    public string? ProviderOptionsJson { get; init; }

    /// <summary>Gets the time provider used for timestamps and idle sleep timers.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the root directory used to allocate isolated child directories on fork.</summary>
    public string? SessionStateRootDirectory { get; init; }

    /// <summary>Gets an optional callback invoked when this runtime creates a forked child runtime.</summary>
    public Func<SessionRuntime, Task>? OnForked { get; init; }

    /// <summary>Gets an optional callback invoked when this runtime closes or disposes to clean up external bindings.</summary>
    public Func<SessionId, Task>? OnClosed { get; init; }

    /// <summary>Gets an optional callback invoked for each volatile live-only event emitted by this runtime.</summary>
    public Action<SessionId, AgentEvent>? OnVolatileEvent { get; init; }
}
