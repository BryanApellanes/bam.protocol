namespace Bam.Protocol.Client;

/// <summary>
/// Reads an HTTP response body up to a cap, so a hostile or stood-in host can't make the client buffer an unbounded
/// answer. Use it on a response read with <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so nothing past the
/// cap is buffered.
/// </summary>
internal static class BoundedResponseReader
{
    /// <summary>Reads the body, or returns null when it is longer than the cap (by its Content-Length, or by what arrives when it has none).</summary>
    /// <param name="response">The response.</param>
    /// <param name="maximumBytes">The most bytes accepted.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The body, or null when it is too long.</returns>
    public static async Task<byte[]?> ReadAsync(HttpResponseMessage response, int maximumBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maximumBytes)
        {
            return null;
        }

        byte[] buffer = new byte[maximumBytes + 1];
        int read = 0;
        using (Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
            }
        }

        return read > maximumBytes ? null : buffer.AsSpan(0, read).ToArray();
    }
}
