using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Client-to-holder IPC command serialized as a single newline-delimited JSON object.
/// </summary>
internal sealed record HolderIpcCommand
{
    public required string Type { get; init; }

    public ulong? AfterStdoutLine { get; init; }

    public ulong? AfterStderrLine { get; init; }

    public long? LeaseTtlMs { get; init; }

    public string? PayloadBase64 { get; init; }

    public ProcessSignal? Signal { get; init; }

    public long? ExtensionMs { get; init; }
}
