using AgentSdk.Abstractions.Events;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Tracks an open external interaction waiting for human or subagent completion.
/// </summary>
/// <param name="InteractionId">Unique interaction identifier.</param>
/// <param name="Kind">Interaction kind.</param>
/// <param name="Title">Display title or question text.</param>
/// <param name="PayloadJson">Optional structured JSON payload.</param>
/// <param name="Options">Optional selectable choices.</param>
/// <param name="RequestedAtUtc">UTC timestamp when the interaction was opened.</param>
public sealed record PendingInteraction(
    string InteractionId,
    string Kind,
    string Title,
    string? PayloadJson,
    IReadOnlyList<InteractionOption> Options,
    DateTimeOffset RequestedAtUtc);
