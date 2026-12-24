using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// JSON-serializable launch specification passed to a detached holder process.
/// </summary>
internal sealed record HolderLaunchSpec
{
    public required SessionId SessionId { get; init; }

    public required ulong AgentEpoch { get; init; }

    public required string ExecutablePath { get; init; }

    public required IReadOnlyList<string> Arguments { get; init; }

    public required string WorkingDirectory { get; init; }

    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    public IReadOnlyDictionary<string, string> PreLaunchFilesBase64 { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyList<HolderCredentialSpec> Credentials { get; init; } = [];

    public ProcessContainmentPolicy? Containment { get; init; }

    public TimeSpan ParentLeaseTtl { get; init; } = TimeSpan.FromSeconds(45);

    public TimeSpan GracefulShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public long MaxJournalBytes { get; init; } = 64L * 1024 * 1024;

    public bool RequirePeerCredentialCheck { get; init; } = true;
}
