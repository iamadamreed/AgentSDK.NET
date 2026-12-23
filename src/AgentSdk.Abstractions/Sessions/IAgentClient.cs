using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Top-level consumer entry point implemented identically by local and distributed clients.
/// </summary>
public interface IAgentClient : IAsyncDisposable
{
    /// <summary>Creates a new session using the supplied options.</summary>
    /// <param name="options">Session creation options.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IAgentSession> CreateSessionAsync(
        AgentSessionOptions options,
        CancellationToken ct = default);

    /// <summary>Attaches to an existing session by identifier.</summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="options">Optional attach settings.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IAgentSession> AttachSessionAsync(
        SessionId sessionId,
        SessionAttachOptions? options = null,
        CancellationToken ct = default);

    /// <summary>Forks an existing warm or asleep session into a new child session.</summary>
    /// <param name="sourceSessionId">Parent session identifier.</param>
    /// <param name="options">Optional fork settings.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IAgentSession> ForkSessionAsync(
        SessionId sourceSessionId,
        SessionForkOptions? options = null,
        CancellationToken ct = default);

    /// <summary>Executes a single-shot run and returns the final turn result and snapshot.</summary>
    /// <param name="request">The run request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        CancellationToken ct = default);

    /// <summary>Executes a single-shot run while streaming normalized events.</summary>
    /// <param name="request">The run request.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<AgentEvent> StreamRunAsync(
        AgentRunRequest request,
        CancellationToken ct = default);

    /// <summary>Lists persisted sessions matching an optional filter.</summary>
    /// <param name="filter">Optional filter criteria.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default);

    /// <summary>Lists known worker nodes serving sessions.</summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(
        CancellationToken ct = default);
}
