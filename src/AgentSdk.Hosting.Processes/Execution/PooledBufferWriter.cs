using System.Buffers;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// A zero-dependency <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}.Shared"/>
/// (or a caller-supplied pool) that avoids large-object-heap allocations for transient buffers
/// and zeroes written bytes before returning buffers to the pool.
/// </summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int DefaultInitialBufferSize = 256;

    private readonly ArrayPool<byte> _pool;
    private byte[]? _buffer;
    private int _index;

    /// <summary>
    /// Initializes a new instance of the <see cref="PooledBufferWriter"/> class using
    /// <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    /// <param name="initialCapacity">Minimum initial buffer capacity in bytes.</param>
    internal PooledBufferWriter(int initialCapacity = DefaultInitialBufferSize)
        : this(initialCapacity, ArrayPool<byte>.Shared)
    {
    }

    internal PooledBufferWriter(int initialCapacity, ArrayPool<byte> pool)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialCapacity);
        ArgumentNullException.ThrowIfNull(pool);

        _pool = pool;
        _buffer = pool.Rent(initialCapacity);
        _index = 0;
    }

    /// <summary>Gets the number of bytes written to the buffer so far.</summary>
    public int WrittenCount => _index;

    /// <summary>Gets the total capacity of the currently rented backing buffer.</summary>
    public int Capacity => Volatile.Read(ref _buffer) is { } buffer ? buffer.Length : 0;

    /// <summary>Gets the remaining writable capacity in the currently rented backing buffer.</summary>
    public int FreeCapacity => Volatile.Read(ref _buffer) is { } buffer ? buffer.Length - _index : 0;

    /// <summary>Gets the bytes written to the buffer so far as a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public ReadOnlyMemory<byte> WrittenMemory
    {
        get
        {
            byte[] buffer = ThrowIfDisposed();
            return buffer.AsMemory(0, _index);
        }
    }

    /// <summary>Gets the bytes written to the buffer so far as a <see cref="ReadOnlySpan{T}"/>.</summary>
    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
            byte[] buffer = ThrowIfDisposed();
            return buffer.AsSpan(0, _index);
        }
    }

    /// <summary>Zeroes the written portion of the buffer and resets <see cref="WrittenCount"/> to zero.</summary>
    public void Clear()
    {
        byte[] buffer = ThrowIfDisposed();
        if (_index > 0)
        {
            buffer.AsSpan(0, _index).Clear();
            _index = 0;
        }
    }

    /// <inheritdoc />
    public void Advance(int count)
    {
        byte[] buffer = ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (_index > buffer.Length - count)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        _index += count;
    }

    /// <inheritdoc />
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        byte[] buffer = CheckAndResizeBuffer(sizeHint);
        return buffer.AsMemory(_index);
    }

    /// <inheritdoc />
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        byte[] buffer = CheckAndResizeBuffer(sizeHint);
        return buffer.AsSpan(_index);
    }

    /// <summary>Zeroes written bytes and returns the backing buffer to the pool exactly once.</summary>
    public void Dispose()
    {
        byte[]? buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is null)
        {
            return;
        }

        int written = _index;
        _index = 0;
        if (written > 0 && written <= buffer.Length)
        {
            buffer.AsSpan(0, written).Clear();
        }

        _pool.Return(buffer);
    }

    private byte[] CheckAndResizeBuffer(int sizeHint)
    {
        byte[] buffer = ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);

        if (sizeHint == 0)
        {
            sizeHint = 1;
        }

        if (sizeHint <= buffer.Length - _index)
        {
            return buffer;
        }

        long needed = (long)_index + sizeHint;
        if (needed > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"Cannot allocate a buffer larger than {Array.MaxLength} bytes (requested {needed}).");
        }

        long doubled = (long)buffer.Length * 2;
        int newSize = (int)Math.Min(Math.Max(doubled, needed), Array.MaxLength);

        byte[] next = _pool.Rent(newSize);
        if (_index > 0)
        {
            buffer.AsSpan(0, _index).CopyTo(next);
            buffer.AsSpan(0, _index).Clear();
        }

        _pool.Return(buffer);
        Volatile.Write(ref _buffer, next);
        return next;
    }

    private byte[] ThrowIfDisposed()
    {
        byte[]? buffer = Volatile.Read(ref _buffer);
        ObjectDisposedException.ThrowIf(buffer is null, this);
        return buffer;
    }
}
