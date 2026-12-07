using Microsoft.AspNetCore.Http;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// A read-only request body that fails with a 413 <see cref="BadHttpRequestException"/> as soon as more than a set
/// number of bytes has been read, so a body without a <c>Content-Length</c> can't be read past the limit
/// (bam.protocol#126). <see cref="ActorAuthenticationMiddleware"/> wraps every request body it gates in one.
/// </summary>
internal sealed class BoundedRequestBodyStream : Stream
{
    private readonly Stream _inner;
    private readonly long _limit;
    private long _read;

    /// <summary>Wraps <paramref name="inner"/>, allowing at most <paramref name="limit"/> bytes to be read.</summary>
    /// <param name="inner">The request body.</param>
    /// <param name="limit">The most bytes a reader may take.</param>
    public BoundedRequestBodyStream(Stream inner, long limit)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _limit = limit;
    }

    /// <summary>Gets the number of bytes read so far.</summary>
    public long BytesRead => _read;

    public override bool CanRead => _inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Count(_inner.Read(buffer, offset, Allowed(count)));
    }

    public override int Read(Span<byte> buffer)
    {
        return Count(_inner.Read(buffer.Slice(0, Allowed(buffer.Length))));
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return Count(await _inner.ReadAsync(buffer, offset, Allowed(count), cancellationToken).ConfigureAwait(false));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return Count(await _inner.ReadAsync(buffer.Slice(0, Allowed(buffer.Length)), cancellationToken).ConfigureAwait(false));
    }

    // Reads at most one byte past the limit, so a body exactly at the limit ends cleanly and a longer one is caught
    // without taking more of it.
    private int Allowed(int asked)
    {
        long remaining = _limit - _read + 1;
        return asked <= 0 ? asked : (int)Math.Min(asked, Math.Max(remaining, 1));
    }

    private int Count(int got)
    {
        _read += got;
        if (_read > _limit)
        {
            throw new BadHttpRequestException($"The request body is larger than {_limit} bytes.", StatusCodes.Status413PayloadTooLarge);
        }
        return got;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    // The server owns the body it wraps, so disposing this stream leaves the inner one alone.
}
