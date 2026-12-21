namespace Bam.Protocol.Client.Sealed;

/// <summary>
/// Thrown when a <see cref="SealedSessionOpener"/> can't open a session it can trust. The client must not use the
/// session; it may try again with a new one.
/// </summary>
public sealed class SealedSessionException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="statusCode">The HTTP status the host answered with, or 0 when the answer was refused after a success status.</param>
    /// <param name="innerException">The cause, if any.</param>
    public SealedSessionException(string message, int statusCode, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    /// <summary>Gets the HTTP status the host answered with.</summary>
    public int StatusCode { get; }
}
