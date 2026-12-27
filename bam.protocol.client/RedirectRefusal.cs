namespace Bam.Protocol.Client;

/// <summary>
/// Recognises a redirect answer and describes it as a refusal. The clients in this library don't follow redirects:
/// a call's body is never resent to, and a reply is never accepted from, an address the call wasn't sent to
/// (bam.protocol#136).
/// </summary>
internal static class RedirectRefusal
{
    /// <summary>Gets whether the answer is a 3xx.</summary>
    public static bool IsRedirect(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        return status >= 300 && status <= 399;
    }

    /// <summary>
    /// Describes the refusal of a 3xx answer. It names the status and the origin (scheme, host and port) of the
    /// <c>Location</c> header only: never its userinfo, path or query, and never the answer's body.
    /// </summary>
    public static string Describe(HttpResponseMessage response)
    {
        return $"The host answered {(int)response.StatusCode} naming {Named(response.Headers.Location)}, and redirects aren't followed. Configure the client with the address that answers the call (for example the www address rather than the bare domain).";
    }

    private static string Named(Uri? location)
    {
        if (location is null)
        {
            return "no location";
        }

        // Scheme, host and port only: GetLeftPart(Authority) would keep any user:password@ the header carried.
        return location.IsAbsoluteUri
            ? $"'{location.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)}'"
            : "a path on the host";
    }
}
