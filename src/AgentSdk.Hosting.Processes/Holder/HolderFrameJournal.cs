using System.Buffers.Binary;
using System.Text.Json;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Execution.Native;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Append-only, CRC-32 checksummed binary frame journal with torn-write truncation recovery.
/// </summary>
/// <remarks>
/// Frame layout: <c>[4B magic "AGJF"][1B kind][8B lineNumber][8B timestampUtcTicks][4B payloadLen][payload][4B CRC32]</c>.
/// All multi-byte integers are little-endian. The CRC-32 covers <c>kind</c> through the end of <c>payload</c>.
/// </remarks>
public sealed class HolderFrameJournal : IDisposable
{
    private const int MagicLength = 4;
    private const int HeaderLength = MagicLength + 1 + 8 + 8 + 4; // 25 bytes
    private const int FooterLength = 4; // CRC-32
    private const int FrameOverhead = HeaderLength + FooterLength; // 29 bytes
    private const int MaxFramePayloadBytes = 64 * 1024 * 1024;
    private static readonly byte[] s_magic = [(byte)'A', (byte)'G', (byte)'J', (byte)'F'];

    private readonly Lock _gate = new();
    private readonly FileStream _stream;
    private readonly long _maxJournalBytes;
    private readonly List<FrameIndexEntry> _entries = [];
    private long _currentLength;
    private ulong _lastStdoutLine;
    private ulong _lastStderrLine;
    private ProcessExitInfo? _exitInfo;
    private bool _disposed;

    private HolderFrameJournal(FileStream stream, long maxJournalBytes)
    {
        _stream = stream;
        _maxJournalBytes = Math.Max(0, maxJournalBytes);
    }

    /// <summary>Gets the number of trailing corrupted or truncated bytes removed during recovery.</summary>
    public long RecoveredTruncatedBytes { get; private set; }

    /// <summary>Gets the highest stdout line number recorded in the journal.</summary>
    public ulong LastStdoutLine
    {
        get
        {
            lock (_gate)
            {
                return _lastStdoutLine;
            }
        }
    }

    /// <summary>Gets the highest stderr line number recorded in the journal.</summary>
    public ulong LastStderrLine
    {
        get
        {
            lock (_gate)
            {
                return _lastStderrLine;
            }
        }
    }

    /// <summary>Gets the decoded terminal exit information if an <see cref="HolderFrameKind.Exit"/> frame was recorded.</summary>
    public ProcessExitInfo? ExitInfo
    {
        get
        {
            lock (_gate)
            {
                return _exitInfo;
            }
        }
    }

    /// <summary>
    /// Opens an existing journal file or creates a new one, truncating any trailing torn or CRC-mismatched frame.
    /// </summary>
    /// <param name="path">Absolute or relative path to the journal file.</param>
    /// <param name="maxJournalBytes">Maximum byte budget enforced for non-exit frames (default 64 MiB).</param>
    /// <returns>An opened and recovered <see cref="HolderFrameJournal"/> instance.</returns>
    public static HolderFrameJournal OpenOrRecover(string path, long maxJournalBytes = 64L * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string fullPath = Path.GetFullPath(path);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            HolderFileSecurity.CreateRestrictedDirectory(parentDir);
        }

        FileStream stream = OpenJournalStream(fullPath);
        try
        {
            HolderFrameJournal journal = new(stream, maxJournalBytes);
            journal.RecoverExistingFrames();
            return journal;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Appends a checksummed frame to the journal. Non-exit frames that would exceed <c>maxJournalBytes</c>
    /// are dropped cleanly so runaway output never crashes the holder, while <see cref="HolderFrameKind.Exit"/>
    /// frames are always persisted.
    /// </summary>
    /// <param name="kind">Frame payload kind.</param>
    /// <param name="lineNumber">Monotonic line number for stdout/stderr frames, or <c>0</c> for exit frames.</param>
    /// <param name="timestampUtc">UTC timestamp for the frame.</param>
    /// <param name="payload">Raw UTF-8 payload bytes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A completed <see cref="ValueTask"/> once the frame is flushed to the OS page cache (or dropped on cap).</returns>
    public ValueTask AppendAsync(
        HolderFrameKind kind,
        ulong lineNumber,
        DateTimeOffset timestampUtc,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        ValidateFrameKind(kind);
        ct.ThrowIfCancellationRequested();

        if (payload.Length > MaxFramePayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                payload.Length,
                $"Journal frame payload exceeds maximum length of {MaxFramePayloadBytes} bytes.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            long frameLength = FrameOverhead + (long)payload.Length;
            if (kind != HolderFrameKind.Exit && _currentLength + frameLength > _maxJournalBytes)
            {
                return ValueTask.CompletedTask;
            }

            WriteFrameLocked(kind, lineNumber, timestampUtc.UtcTicks, payload.Span);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Returns all journal frames of the specified <paramref name="kind"/> with
    /// <see cref="HolderFrame.LineNumber"/> strictly greater than <paramref name="afterLine"/>,
    /// sorted monotonically with no duplicates.
    /// </summary>
    /// <param name="kind">The frame kind to read.</param>
    /// <param name="afterLine">Exclusive lower bound on line number.</param>
    /// <returns>Ordered list of matching frames.</returns>
    public IReadOnlyList<HolderFrame> ReadFramesAfter(HolderFrameKind kind, ulong afterLine)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            List<FrameIndexEntry> matching = [];
            for (int i = 0; i < _entries.Count; i++)
            {
                FrameIndexEntry entry = _entries[i];
                if (entry.Kind == kind && entry.LineNumber > afterLine)
                {
                    matching.Add(entry);
                }
            }

            if (matching.Count == 0)
            {
                return [];
            }

            matching.Sort(static (a, b) => a.LineNumber.CompareTo(b.LineNumber));
            return ReadMatchingFramesLocked(matching);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stream.Dispose();
        }
    }

    private static FileStream OpenJournalStream(string fullPath)
    {
        bool existed = File.Exists(fullPath);
        FileStreamOptions options = new()
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read,
            BufferSize = 4096,
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        FileStream stream = new(fullPath, options);
        if (!existed)
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsSecretAcl.ApplyFileAcl(fullPath);
            }
            else
            {
                File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        return stream;
    }

    private void RecoverExistingFrames()
    {
        long originalLength = _stream.Length;
        long offset = 0;
        byte[] header = new byte[HeaderLength];
        byte[] crcBuffer = new byte[FooterLength];

        while (offset < originalLength)
        {
            if (!TryReadValidFrameAt(offset, originalLength, header, crcBuffer, out FrameIndexEntry entry, out long nextOffset))
            {
                break;
            }

            RecordEntryMetadata(entry);
            offset = nextOffset;
        }

        if (offset < originalLength)
        {
            _stream.SetLength(offset);
            _stream.Flush(flushToDisk: true);
            RecoveredTruncatedBytes = originalLength - offset;
        }

        _currentLength = offset;
        _stream.Position = offset;
    }

    private bool TryReadValidFrameAt(
        long offset,
        long fileLength,
        byte[] header,
        byte[] crcBuffer,
        out FrameIndexEntry entry,
        out long nextOffset)
    {
        entry = default;
        nextOffset = offset;

        if (!TryParseHeaderAt(offset, fileLength, header, out HolderFrameKind kind, out ulong lineNumber, out long timestampTicks, out int payloadLen))
        {
            return false;
        }

        byte[] payload = payloadLen == 0 ? [] : new byte[payloadLen];
        if ((payloadLen > 0 && !TryReadExact(_stream, payload)) || !TryReadExact(_stream, crcBuffer))
        {
            return false;
        }

        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(crcBuffer);
        uint crc = Crc32.Update(Crc32.InitialValue, header.AsSpan(MagicLength));
        crc = Crc32.Update(crc, payload);
        if (Crc32.Finalize(crc) != expectedCrc)
        {
            return false;
        }

        if (kind == HolderFrameKind.Exit)
        {
            _exitInfo = TryDeserializeExitInfo(payload);
        }

        entry = new FrameIndexEntry(kind, lineNumber, timestampTicks, offset + HeaderLength, payloadLen);
        nextOffset = offset + HeaderLength + payloadLen + FooterLength;
        return true;
    }

    private bool TryParseHeaderAt(
        long offset,
        long fileLength,
        byte[] header,
        out HolderFrameKind kind,
        out ulong lineNumber,
        out long timestampTicks,
        out int payloadLen)
    {
        kind = default;
        lineNumber = 0;
        timestampTicks = 0;
        payloadLen = 0;

        if (fileLength - offset < FrameOverhead)
        {
            return false;
        }

        _stream.Position = offset;
        if (!TryReadExact(_stream, header) || !header.AsSpan(0, MagicLength).SequenceEqual(s_magic))
        {
            return false;
        }

        kind = (HolderFrameKind)header[4];
        if (!IsValidFrameKind(kind))
        {
            return false;
        }

        lineNumber = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(5, 8));
        timestampTicks = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(13, 8));
        payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(21, 4));
        if (payloadLen < 0 || payloadLen > MaxFramePayloadBytes)
        {
            return false;
        }

        long remainingAfterHeader = fileLength - (offset + HeaderLength);
        return remainingAfterHeader >= (long)payloadLen + FooterLength;
    }

    private void WriteFrameLocked(
        HolderFrameKind kind,
        ulong lineNumber,
        long timestampUtcTicks,
        ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        s_magic.CopyTo(header);
        header[4] = (byte)kind;
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(5, 8), lineNumber);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(13, 8), timestampUtcTicks);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(21, 4), payload.Length);

        uint crc = Crc32.Update(Crc32.InitialValue, header[MagicLength..]);
        crc = Crc32.Update(crc, payload);
        uint finalCrc = Crc32.Finalize(crc);

        Span<byte> footer = stackalloc byte[FooterLength];
        BinaryPrimitives.WriteUInt32LittleEndian(footer, finalCrc);

        long payloadOffset = _currentLength + HeaderLength;
        _stream.Position = _currentLength;
        _stream.Write(header);
        if (!payload.IsEmpty)
        {
            _stream.Write(payload);
        }

        _stream.Write(footer);
        _stream.Flush(flushToDisk: kind == HolderFrameKind.Exit);

        _currentLength += FrameOverhead + payload.Length;
        RecordEntryMetadata(new FrameIndexEntry(kind, lineNumber, timestampUtcTicks, payloadOffset, payload.Length));

        if (kind == HolderFrameKind.Exit)
        {
            _exitInfo = TryDeserializeExitInfo(payload);
        }
    }

    private List<HolderFrame> ReadMatchingFramesLocked(List<FrameIndexEntry> matching)
    {
        List<HolderFrame> result = new(matching.Count);
        ulong? previousLine = null;
        long savedPosition = _stream.Position;

        try
        {
            for (int i = 0; i < matching.Count; i++)
            {
                FrameIndexEntry entry = matching[i];
                if (previousLine == entry.LineNumber)
                {
                    continue;
                }

                previousLine = entry.LineNumber;
                byte[] payload = entry.PayloadLength == 0 ? [] : new byte[entry.PayloadLength];
                if (entry.PayloadLength > 0)
                {
                    _stream.Position = entry.PayloadOffset;
                    if (!TryReadExact(_stream, payload))
                    {
                        break;
                    }
                }

                DateTimeOffset timestamp = ClampUtcTicks(entry.TimestampUtcTicks);
                result.Add(new HolderFrame(entry.Kind, entry.LineNumber, timestamp, payload));
            }
        }
        finally
        {
            _stream.Position = savedPosition;
        }

        return result;
    }

    private void RecordEntryMetadata(FrameIndexEntry entry)
    {
        _entries.Add(entry);
        if (entry.Kind == HolderFrameKind.Stdout && entry.LineNumber > _lastStdoutLine)
        {
            _lastStdoutLine = entry.LineNumber;
        }
        else if (entry.Kind == HolderFrameKind.Stderr && entry.LineNumber > _lastStderrLine)
        {
            _lastStderrLine = entry.LineNumber;
        }
    }

    private static DateTimeOffset ClampUtcTicks(long ticks)
    {
        long min = DateTimeOffset.MinValue.UtcTicks;
        long max = DateTimeOffset.MaxValue.UtcTicks;
        long clamped = Math.Clamp(ticks, min, max);
        return new DateTimeOffset(clamped, TimeSpan.Zero);
    }

    private static ProcessExitInfo? TryDeserializeExitInfo(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(payload, HolderJsonContext.Default.ProcessExitInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryReadExact(FileStream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer[totalRead..]);
            if (read <= 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    private static bool IsValidFrameKind(HolderFrameKind kind)
    {
        return kind is HolderFrameKind.Stdout or HolderFrameKind.Stderr or HolderFrameKind.Exit;
    }

    private static void ValidateFrameKind(HolderFrameKind kind)
    {
        if (!IsValidFrameKind(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported holder frame kind.");
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct FrameIndexEntry(
        HolderFrameKind Kind,
        ulong LineNumber,
        long TimestampUtcTicks,
        long PayloadOffset,
        int PayloadLength);
}
