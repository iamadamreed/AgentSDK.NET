using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Options controlling how an existing warm or asleep session is forked.
/// </summary>
public sealed record SessionForkOptions
{
    /// <summary>Gets an optional explicit identifier for the forked child session.</summary>
    public SessionId? ChildSessionId { get; init; }

    /// <summary>Gets an optional new working directory (such as a fresh isolated branch clone).</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets an optional branch name label recorded for traceability.</summary>
    public string? BranchName { get; init; }

    /// <summary>Gets an optional override for the sticky account identifier (defaults to parent account).</summary>
    public AccountId? AccountId { get; init; }
}
