using System.Runtime.InteropServices;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Represents a single integrity-verified record read from a <see cref="HolderFrameJournal"/>.
/// </summary>
/// <param name="Kind">The frame payload kind.</param>
/// <param name="LineNumber">The monotonic line number for stdout/stderr frames, or <c>0</c> for exit frames.</param>
/// <param name="TimestampUtc">The UTC timestamp captured when the frame was recorded.</param>
/// <param name="Payload">The raw UTF-8 frame payload bytes.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct HolderFrame(
    HolderFrameKind Kind,
    ulong LineNumber,
    DateTimeOffset TimestampUtc,
    ReadOnlyMemory<byte> Payload);
