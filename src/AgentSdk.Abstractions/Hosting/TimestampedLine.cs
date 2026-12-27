using System.Runtime.InteropServices;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Represents a single numbered UTF-8 line read from a process stdout stream.
/// </summary>
/// <param name="LineNumber">Monotonic 1-based line number for idempotent replay.</param>
/// <param name="ReadAtUtc">UTC timestamp captured when the line was read.</param>
/// <param name="Payload">Raw UTF-8 bytes excluding the line terminator.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct TimestampedLine(
    ulong LineNumber,
    DateTimeOffset ReadAtUtc,
    ReadOnlyMemory<byte> Payload);
