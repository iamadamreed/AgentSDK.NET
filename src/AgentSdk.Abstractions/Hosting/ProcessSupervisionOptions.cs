namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Configuration for durable out-of-process holder supervision and reattachment.
/// </summary>
public sealed record ProcessSupervisionOptions
{
    /// <summary>Gets the optional root directory used to store per-session holder state, journals, and IPC sockets.</summary>
    public string? StateRootDirectory { get; init; }

    /// <summary>Gets the time-to-live for a parent lease before a detached holder terminates its child process.</summary>
    public TimeSpan ParentLeaseTtl { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Gets the interval at which an attached parent renews its lease with the holder process.</summary>
    public TimeSpan LeaseRenewInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the maximum duration to wait when connecting to a holder IPC endpoint during reattachment.</summary>
    public TimeSpan ReattachConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the maximum journal size in bytes retained per supervised process stream.</summary>
    public long MaxJournalBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets a value indicating whether holder IPC connections must verify peer credentials.</summary>
    public bool RequirePeerCredentialCheck { get; init; } = true;

    /// <summary>Gets the optional path to the holder executable used to supervise child processes.</summary>
    public string? HolderExecutablePath { get; init; }

    /// <summary>Gets optional base command-line arguments prepended when launching the holder executable.</summary>
    public IReadOnlyList<string> HolderBaseArguments { get; init; } = [];
}
