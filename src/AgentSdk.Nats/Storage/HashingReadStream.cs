using System.Security.Cryptography;

namespace AgentSdk.Nats.Storage;

internal sealed class HashingReadStream(Stream inner) : Stream
{
    private readonly IncrementalHash _hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private string? _finalHash;

    public long BytesRead { get; private set; }

    public string GetFinalSha256Hex()
    {
        if (_finalHash is not null)
        {
            return _finalHash;
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _hasher.GetHashAndReset(hash);
        return _finalHash = Convert.ToHexStringLower(hash);
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = inner.Read(buffer, offset, count);
        if (read > 0)
        {
            _hasher.AppendData(buffer.AsSpan(offset, read));
            BytesRead += read;
        }

        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        int read = inner.Read(buffer);
        if (read > 0)
        {
            _hasher.AppendData(buffer[..read]);
            BytesRead += read;
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            _hasher.AppendData(buffer.Span[..read]);
            BytesRead += read;
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hasher.Dispose();
        }

        base.Dispose(disposing);
    }
}
