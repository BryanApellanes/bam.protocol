using System.Net;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Thrown when signing in, registering, getting a token or calling a protected resource fails.  The message is meant
/// for the person: it says what went wrong in plain words and never carries a token, a key or a code.
/// </summary>
public sealed class OauthClientException : Exception
{
    /// <summary>Makes the exception.</summary>
    /// <param name="message">What went wrong, in plain words.</param>
    /// <param name="status">The HTTP status that came back, when there was one.</param>
    /// <param name="error">The OAuth or resource error code that came back, when there was one.</param>
    public OauthClientException(string message, HttpStatusCode? status = null, string? error = null) : base(message)
    {
        Status = status;
        Error = error;
    }

    /// <summary>Makes the exception around another one.</summary>
    /// <param name="message">What went wrong, in plain words.</param>
    /// <param name="inner">What was thrown.</param>
    public OauthClientException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>The HTTP status that came back, when there was one.</summary>
    public HttpStatusCode? Status { get; }

    /// <summary>The OAuth or resource error code that came back, such as <c>invalid_grant</c>, when there was one.</summary>
    public string? Error { get; }
}
