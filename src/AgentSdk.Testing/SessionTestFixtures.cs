using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Testing;

/// <summary>
/// Convenience factory methods for creating valid test fixtures with minimal boilerplate.
/// </summary>
public static class SessionTestFixtures
{
    /// <summary>Gets the canonical deterministic UTC anchor timestamp used by default fixtures.</summary>
    public static DateTimeOffset DefaultTimestampUtc { get; } = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Creates a valid <see cref="AgentSessionOptions"/> instance.
    /// </summary>
    /// <param name="workingDirectory">Working directory for the session.</param>
    /// <param name="sessionId">Optional session identifier.</param>
    /// <param name="provider">Optional provider identifier override.</param>
    /// <param name="agent">Optional agent slug.</param>
    /// <param name="model">Optional model override.</param>
    public static AgentSessionOptions CreateSessionOptions(
        string workingDirectory = "/tmp/agentsdk-test",
        SessionId? sessionId = null,
        AgentProviderId? provider = null,
        string? agent = null,
        string? model = null)
    {
        return new AgentSessionOptions
        {
            WorkingDirectory = workingDirectory,
            SessionId = sessionId,
            ProviderOverride = provider,
            Agent = agent,
            ModelOverride = model,
        };
    }

    /// <summary>
    /// Creates a valid <see cref="SessionSnapshot"/> instance.
    /// </summary>
    /// <param name="sessionId">Optional session identifier (defaults to <c>sess-test</c>).</param>
    /// <param name="provider">Optional provider identifier (defaults to <c>claude</c>).</param>
    /// <param name="state">Lifecycle state for the snapshot.</param>
    /// <param name="updatedAtUtc">Optional UTC timestamp.</param>
    /// <param name="lastSequence">Optional last durable sequence number.</param>
    public static SessionSnapshot CreateSnapshot(
        SessionId? sessionId = null,
        AgentProviderId? provider = null,
        SessionState state = SessionState.WarmIdle,
        DateTimeOffset? updatedAtUtc = null,
        ulong lastSequence = 1)
    {
        return new SessionSnapshot
        {
            SessionId = sessionId ?? new SessionId("sess-test"),
            Provider = provider ?? AgentProviderId.Claude,
            State = state,
            LastSequence = lastSequence,
            UpdatedAtUtc = updatedAtUtc ?? DefaultTimestampUtc,
        };
    }

    /// <summary>
    /// Creates a valid <see cref="TurnResult"/> instance.
    /// </summary>
    /// <param name="sessionId">Optional session identifier (defaults to <c>sess-test</c>).</param>
    /// <param name="turnId">Turn identifier.</param>
    /// <param name="sendKey">Idempotency send key.</param>
    /// <param name="outcome">Terminal turn outcome.</param>
    /// <param name="responseText">Assistant response text.</param>
    /// <param name="structuredOutputJson">Optional structured JSON output.</param>
    /// <param name="usage">Optional token usage totals.</param>
    public static TurnResult CreateTurnResult(
        SessionId? sessionId = null,
        string turnId = "turn-1",
        string sendKey = "send-1",
        TurnOutcome outcome = TurnOutcome.Success,
        string responseText = "ok",
        string? structuredOutputJson = null,
        TurnUsage? usage = null)
    {
        return new TurnResult
        {
            SessionId = sessionId ?? new SessionId("sess-test"),
            TurnId = turnId,
            SendKey = sendKey,
            Outcome = outcome,
            ResponseText = responseText,
            StructuredOutputJson = structuredOutputJson,
            Usage = usage ?? new TurnUsage(),
        };
    }

    /// <summary>
    /// Creates a valid <see cref="AgentRunResult"/> pairing a <see cref="TurnResult"/> with a matching <see cref="SessionSnapshot"/>.
    /// </summary>
    /// <param name="sessionId">Optional session identifier (defaults to <c>sess-test</c>).</param>
    /// <param name="provider">Optional provider identifier (defaults to <c>claude</c>).</param>
    /// <param name="responseText">Assistant response text.</param>
    /// <param name="outcome">Terminal turn outcome.</param>
    /// <param name="structuredOutputJson">Optional structured JSON output.</param>
    /// <param name="usage">Optional token usage totals.</param>
    /// <param name="updatedAtUtc">Optional snapshot timestamp.</param>
    public static AgentRunResult CreateRunResult(
        SessionId? sessionId = null,
        AgentProviderId? provider = null,
        string responseText = "ok",
        TurnOutcome outcome = TurnOutcome.Success,
        string? structuredOutputJson = null,
        TurnUsage? usage = null,
        DateTimeOffset? updatedAtUtc = null)
    {
        SessionId effectiveId = sessionId ?? new SessionId("sess-test");
        TurnResult turn = CreateTurnResult(effectiveId, outcome: outcome, responseText: responseText, structuredOutputJson: structuredOutputJson, usage: usage);
        SessionSnapshot snapshot = CreateSnapshot(effectiveId, provider, updatedAtUtc: updatedAtUtc);
        return new AgentRunResult(turn, snapshot);
    }

    /// <summary>
    /// Creates a volatile <see cref="ContentDeltaEvent"/> fixture.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="itemId">Item identifier.</param>
    /// <param name="deltaText">Text chunk.</param>
    /// <param name="byteOffset">Byte offset.</param>
    /// <param name="eventId">Event identifier.</param>
    /// <param name="timestampUtc">Optional event timestamp.</param>
    public static ContentDeltaEvent CreateContentDelta(
        SessionId sessionId,
        string itemId,
        string deltaText,
        ulong byteOffset = 0,
        string eventId = "evt-delta-1",
        DateTimeOffset? timestampUtc = null)
    {
        DateTimeOffset ts = timestampUtc ?? DefaultTimestampUtc;
        return new ContentDeltaEvent
        {
            SessionId = sessionId,
            Sequence = 0,
            JournalEpoch = "j1",
            ItemId = itemId,
            ByteOffset = byteOffset,
            DeltaText = deltaText,
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
            EventId = eventId,
        };
    }

    /// <summary>
    /// Creates a completed <see cref="TurnEvent"/> fixture.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="turnId">Turn identifier.</param>
    /// <param name="outcome">Turn outcome.</param>
    /// <param name="sequence">Durable sequence number.</param>
    /// <param name="structuredOutputJson">Optional structured JSON output.</param>
    /// <param name="eventId">Event identifier.</param>
    /// <param name="timestampUtc">Optional event timestamp.</param>
    public static TurnEvent CreateTurnCompleted(
        SessionId sessionId,
        string turnId = "turn-1",
        TurnOutcome outcome = TurnOutcome.Success,
        ulong sequence = 1,
        string? structuredOutputJson = null,
        string eventId = "evt-turn-1",
        DateTimeOffset? timestampUtc = null)
    {
        DateTimeOffset ts = timestampUtc ?? DefaultTimestampUtc;
        return new TurnEvent
        {
            SessionId = sessionId,
            Sequence = sequence,
            JournalEpoch = "j1",
            TurnId = turnId,
            IsCompleted = true,
            Outcome = outcome,
            StructuredOutputJson = structuredOutputJson,
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
            EventId = eventId,
        };
    }
}
