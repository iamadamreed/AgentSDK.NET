using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Persisted on-disk metadata describing a holder instance and its supervised child process.
/// </summary>
internal sealed record HolderMetadata
{
    public required SessionId SessionId { get; init; }

    public required ulong AgentEpoch { get; init; }

    public required ProcessIdentity ChildIdentity { get; init; }

    public required int HolderProcessId { get; init; }

    public required long HolderStartTimeUtcTicks { get; init; }

    public required string SocketOrPipePath { get; init; }

    public required string JournalPath { get; init; }

    public string? SecretsDirectory { get; init; }

    public required DateTimeOffset LeaseExpiresAtUtc { get; init; }

    public required string StateDirectory { get; init; }

    public bool Exited { get; init; }
}
