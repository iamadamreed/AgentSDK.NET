using System.Runtime.InteropServices;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Stable OS-level identity of a supervised process used to guard against PID reuse.
/// </summary>
/// <param name="ProcessId">The operating-system process identifier.</param>
/// <param name="StartTimeUtcTicks">The UTC start timestamp ticks reported by the OS for <paramref name="ProcessId"/>.</param>
/// <param name="HolderProcessId">The optional supervising holder/shim process identifier.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ProcessIdentity(
    long ProcessId,
    long StartTimeUtcTicks,
    long? HolderProcessId = null);
