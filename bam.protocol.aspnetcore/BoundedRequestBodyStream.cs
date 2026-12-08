using Microsoft.AspNetCore.Http;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// A read-only request body that fails with a 413 <see cref="BadHttpRequestException"/> as soon as more than a set
/// number of bytes has been read, so a body without a <c>Content-Length</c> can't be read past the limit
/// (bam.protocol#126). <see cref="ActorAuthenticationMiddleware"/> wraps every request body it sees in one, and
/// <see cref="RequestProofEvaluator"/> wraps an unbuffered body before it digests it.
/// </summary>
/// <remarks>
/// <see cref="LimitExceeded"/> records that the body was too large even when the exception never reaches the
/// caller: minimal-API body binding catches it (it is an <see cref="IOException"/>) and answers 400, so the
/// middleware checks the flag after the endpoint has run. A 413 from the stream it wraps (the server's own limit)
/// sets the flag too.
/// </remarks>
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

    /// <summary>Gets whether a read found the body larger than the limit, here or in the server's own limit.</summary>
    public bool LimitExceeded { get; private set; }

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
        try
        {
            return Count(_inner.Read(buffer, offset, Allowed(count)));
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            LimitExceeded = true;
            throw;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return Count(_inner.Read(buffer.Slice(0, Allowed(buffer.Length))));
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            LimitExceeded = true;
            throw;
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        try
        {
            return Count(await _inner.ReadAsync(buffer, offset, Allowed(count), cancellationToken).ConfigureAwait(false));
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            LimitExceeded = true;
            throw;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return Count(await _inner.ReadAsync(buffer.Slice(0, Allowed(buffer.Length)), cancellationToken).ConfigureAwait(false));
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            LimitExceeded = true;
            throw;
        }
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
