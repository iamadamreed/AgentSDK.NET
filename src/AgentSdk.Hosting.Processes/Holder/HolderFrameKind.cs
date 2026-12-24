namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Identifies the payload kind stored in a <see cref="HolderFrame"/> journal record.
/// </summary>
public enum HolderFrameKind : byte
{
    /// <summary>A numbered standard output line emitted by the supervised child process.</summary>
    Stdout = 1,

    /// <summary>A numbered standard error line emitted by the supervised child process.</summary>
    Stderr = 2,

    /// <summary>The terminal exit record containing a serialized process exit payload.</summary>
    Exit = 3,
}
