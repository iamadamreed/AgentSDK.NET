using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Stateful protocol translator mapping between numbered wire lines and normalized <see cref="AgentEvent"/> instances.
/// </summary>
/// <remarks>
/// Implementations ignore duplicate or already-processed <c>lineNumber</c> values to support idempotent replay,
/// and drive protocol handshakes incrementally from <see cref="OnLineAsync"/> rather than blocking connection open.
/// </remarks>
public interface IHarnessConnection
{
    /// <summary>Gets capabilities negotiated during the provider handshake.</summary>
    AgentCapabilities NegotiatedCapabilities { get; }

    /// <summary>Gets the current provider-native session identifier.</summary>
    string VendorSessionId { get; }

    /// <summary>Gets a value indicating whether no turn is currently active.</summary>
    bool IsQuiet { get; }

    /// <summary>
    /// Processes a single numbered stdout line emitted by the process host.
    /// </summary>
    /// <param name="lineNumber">Monotonic 1-based line number.</param>
    /// <param name="line">Raw UTF-8 line bytes without terminator.</param>
    /// <param name="readAtUtc">UTC timestamp captured when the line was read.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct = default);

    /// <summary>
    /// Translates unexpected or graceful process exit into terminal normalized events.
    /// </summary>
    /// <param name="exitInfo">The process exit metadata.</param>
    IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo);

    /// <summary>
    /// Dispatches a user prompt turn to the harness stdin stream.
    /// </summary>
    /// <param name="prompt">The multimodal prompt payload.</param>
    /// <param name="sendKey">Idempotency correlation key.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default);

    /// <summary>
    /// Requests cancellation of the currently active turn.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    ValueTask CancelTurnAsync(CancellationToken ct = default);

    /// <summary>
    /// Sends a graceful session close message when supported by the wire protocol.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    ValueTask CloseAsync(CancellationToken ct = default);
}
