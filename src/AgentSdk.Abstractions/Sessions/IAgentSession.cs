using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Transport-agnostic handle to a live, warm, or hibernated agent session.
/// </summary>
/// <remarks>
/// Sleeping a session terminates the underlying CLI process (0 MB RAM) while preserving durable resume state.
/// Subsequent calls to <see cref="SendAsync"/>, <see cref="ResolveInteractionAsync"/>, or <see cref="ForkAsync"/>
/// transparently wake or branch from the persisted vendor session and cached prompt prefix.
/// </remarks>
public interface IAgentSession : IAsyncDisposable
{
    /// <summary>Gets the session identifier.</summary>
    SessionId Id { get; }

    /// <summary>Gets the harness provider identifier.</summary>
    AgentProviderId Provider { get; }

    /// <summary>Gets the active provider capabilities.</summary>
    AgentCapabilities Capabilities { get; }

    /// <summary>Gets the latest lock-free immutable session snapshot.</summary>
    SessionSnapshot CurrentSnapshot { get; }

    /// <summary>
    /// Executes a turn and returns its aggregated result once completed or yielded.
    /// </summary>
    /// <param name="prompt">The prompt payload.</param>
    /// <param name="options">Optional delivery settings.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<TurnResult> SendAsync(
        PromptInput prompt,
        SendOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// Executes a turn while streaming normalized durable and volatile events.
    /// </summary>
    /// <param name="prompt">The prompt payload.</param>
    /// <param name="options">Optional delivery settings.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<AgentEvent> StreamTurnAsync(
        PromptInput prompt,
        SendOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// Replays durable events strictly after <paramref name="afterSequence"/>, then streams live events.
    /// </summary>
    /// <param name="afterSequence">Cursor sequence number.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<AgentEvent> WatchEventsAsync(
        ulong afterSequence = 0,
        CancellationToken ct = default);

    /// <summary>
    /// Interrupts the currently running turn if active.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task InterruptAsync(CancellationToken ct = default);

    /// <summary>
    /// Resolves a pending external interaction and wakes the session via <c>Resume</c> if asleep.
    /// </summary>
    /// <param name="resolution">The resolution payload.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ResolveInteractionAsync(
        InteractionResolution resolution,
        CancellationToken ct = default);

    /// <summary>
    /// Forks this session (whether warm or asleep) onto a new child session sharing cached prefix history.
    /// </summary>
    /// <param name="options">Optional fork configuration.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IAgentSession> ForkAsync(
        SessionForkOptions? options = null,
        CancellationToken ct = default);

    /// <summary>
    /// Eagerly starts and completes handshake for the underlying session process before the first turn.
    /// Safe to call when already warm (no-op).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task WarmAsync(CancellationToken ct = default);

    /// <summary>
    /// Cleanly exits the CLI process (0 MB RAM) while preserving durable resume state.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task SleepAsync(CancellationToken ct = default);

    /// <summary>
    /// Permanently closes the session.
    /// </summary>
    /// <param name="reason">The close reason.</param>
    /// <param name="ct">Cancellation token.</param>
    Task CloseAsync(
        SessionCloseReason reason = SessionCloseReason.Completed,
        CancellationToken ct = default);
}
