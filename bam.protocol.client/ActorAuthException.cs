namespace Bam.Protocol.Client;

/// <summary>Thrown when a host does not issue the server token an <see cref="ActorAuthRequestDecorator"/> asked for.</summary>
public sealed class ActorAuthException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="statusCode">The HTTP status the host answered with.</param>
    /// <param name="innerException">The cause, if any.</param>
    public ActorAuthException(string message, int statusCode, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    /// <summary>Gets the HTTP status the host answered with.</summary>
    public int StatusCode { get; }
}
