namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Choice option presented as part of a human-in-the-loop interaction request.
/// </summary>
/// <param name="Id">Stable option identifier.</param>
/// <param name="Label">Short display label.</param>
/// <param name="Description">Optional explanatory detail.</param>
public sealed record InteractionOption(string Id, string Label, string? Description = null);
