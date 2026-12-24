using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Holder-to-client IPC message serialized as a single newline-delimited JSON object.
/// </summary>
internal sealed record HolderIpcMessage
{
    public required string Type { get; init; }

    public ProcessIdentity? Identity { get; init; }

    public DateTimeOffset? LeaseExpiresAtUtc { get; init; }

    public ulong? LastStdoutLine { get; init; }

    public ulong? LastStderrLine { get; init; }

    public ulong? LineNumber { get; init; }

    public long? TimestampUtcTicks { get; init; }

    public string? PayloadBase64 { get; init; }

    public ProcessExitInfo? ExitInfo { get; init; }

    public string? Message { get; init; }
}
