using System.Collections.Frozen;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Immutable state projection produced purely by <c>SessionFold.Apply</c>.
/// </summary>
public sealed record SessionSnapshot
{
    /// <summary>Gets the session identifier.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Gets the harness provider identifier.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the optional owning run identifier.</summary>
    public RunId? RunId { get; init; }

    /// <summary>Gets the optional canonical agent slug.</summary>
    public string? AgentSlug { get; init; }

    /// <summary>Gets the optional sticky account identifier.</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>Gets the current lifecycle state.</summary>
    public SessionState State { get; init; } = SessionState.AsleepIdle;

    /// <summary>Gets the latest durable journal sequence number.</summary>
    public ulong LastSequence { get; init; }

    /// <summary>Gets the durable journal epoch identifier.</summary>
    public string JournalEpoch { get; init; } = "j1";

    /// <summary>Gets the current worker host epoch.</summary>
    public ulong WorkerEpoch { get; init; }

    /// <summary>Gets the monotonic agent process epoch.</summary>
    public ulong AgentEpoch { get; init; }

    /// <summary>Gets the provider-native session identifier.</summary>
    public string? VendorSessionId { get; init; }

    /// <summary>Gets the currently executing turn identifier, if any.</summary>
    public string? ActiveTurnId { get; init; }

    /// <summary>Gets the total number of completed user turns.</summary>
    public int CompletedTurns { get; init; }

    /// <summary>Gets the total number of completed autonomous harness-initiated turns.</summary>
    public int CompletedAutonomousTurns { get; init; }

    /// <summary>Gets cumulative uncached input tokens.</summary>
    public ulong TotalInputTokens { get; init; }

    /// <summary>Gets cumulative output tokens.</summary>
    public ulong TotalOutputTokens { get; init; }

    /// <summary>Gets cumulative prompt-cache read tokens.</summary>
    public ulong TotalCacheReadTokens { get; init; }

    /// <summary>Gets cumulative prompt-cache write tokens.</summary>
    public ulong TotalCacheWriteTokens { get; init; }

    /// <summary>Gets cumulative 5-minute prompt-cache write tokens.</summary>
    public ulong TotalCacheWrite5mTokens { get; init; }

    /// <summary>Gets cumulative 1-hour prompt-cache write tokens.</summary>
    public ulong TotalCacheWrite1hTokens { get; init; }

    /// <summary>Gets cumulative estimated USD spend.</summary>
    public decimal TotalSpentUsd { get; init; }

    /// <summary>Gets the last cumulative process-reported USD cost for the active agent epoch.</summary>
    public decimal? LastCumulativeProcessCostUsd { get; init; }

    /// <summary>Gets the count of unrecognized wire events folded leniently during replay.</summary>
    public int UnknownEventCount { get; init; }

    /// <summary>Gets the latest observed cache-read ratio.</summary>
    public double LastCacheReadRatio { get; init; }

    /// <summary>Gets the last sleep reason when asleep.</summary>
    public string? SleepReason { get; init; }

    /// <summary>Gets the scheduled wake timestamp when parked for quota backoff.</summary>
    public DateTimeOffset? WakeAtUtc { get; init; }

    /// <summary>Gets currently open external interactions.</summary>
    public IReadOnlyDictionary<string, PendingInteraction> PendingInteractions { get; init; }
        = FrozenDictionary<string, PendingInteraction>.Empty;

    /// <summary>Gets currently active in-harness background tasks keyed by task identifier.</summary>
    public IReadOnlyDictionary<string, BackgroundTaskInfo> ActiveBackgroundTasks { get; init; }
        = FrozenDictionary<string, BackgroundTaskInfo>.Empty;

    /// <summary>Gets idempotency send keys admitted into this session.</summary>
    [JsonConverter(typeof(ReadOnlySetStringJsonConverter))]
    public IReadOnlySet<string> AdmittedSendKeys { get; init; }
        = FrozenSet<string>.Empty;

    /// <summary>Gets the optional last event detail or error text.</summary>
    public string? LastDetail { get; init; }

    /// <summary>Gets the UTC timestamp when the snapshot last changed.</summary>
    public DateTimeOffset UpdatedAtUtc { get; init; }

    /// <summary>Gets the parent session identifier if forked or spawned as a child.</summary>
    public SessionId? ParentSessionId { get; init; }

    /// <summary>Gets the nesting depth within a delegated run tree.</summary>
    public int Depth { get; init; }

    /// <summary>Gets the optional stable OS-level identity of the currently active supervised process.</summary>
    public ProcessIdentity? ActiveProcess { get; init; }

    /// <summary>Gets the latest processed source line number from the active supervised process stream.</summary>
    public ulong LastProcessedSourceLine { get; init; }

    /// <summary>Gets the count of consecutive process failures observed for this session.</summary>
    public int ConsecutiveProcessFailures { get; init; }
}
