namespace AgentSdk.WorkQueue;

/// <summary>
/// Terminal execution outcome memoized by <see cref="WorkItem.IdempotencyKey"/>.
/// </summary>
/// <param name="WorkItemId">Identifier of the completed work item.</param>
/// <param name="IdempotencyKey">Idempotency key under which this result is memoized.</param>
/// <param name="Succeeded">Whether the work item completed successfully.</param>
/// <param name="OutputJson">Optional JSON result payload.</param>
/// <param name="ErrorMessage">Optional error description when <paramref name="Succeeded"/> is <see langword="false"/>.</param>
/// <param name="CompletedAtUtc">UTC timestamp when the work item completed.</param>
public sealed record WorkResult(
    string WorkItemId,
    string IdempotencyKey,
    bool Succeeded,
    string? OutputJson = null,
    string? ErrorMessage = null,
    DateTimeOffset CompletedAtUtc = default);
