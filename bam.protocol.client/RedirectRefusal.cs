namespace Bam.Protocol.Client;

/// <summary>
/// Recognises a redirect answer and describes it as a refusal. The clients in this library don't follow redirects:
/// a call's body is never resent to, and a reply is never accepted from, an address the call wasn't sent to
/// (bam.protocol#136).
/// </summary>
internal static class RedirectRefusal
{
    /// <summary>
    /// Gets whether the answer is a redirect: a 3xx other than 304 Not Modified, which names no other address.
    /// </summary>
    public static bool IsRedirect(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        return status >= 300 && status <= 399 && status != 304;
    }

    /// <summary>
    /// Describes the refusal of a redirect. It names the status and the origin (scheme, host and port) of the
    /// <c>Location</c> header only: never its userinfo, path or query, and never the answer's body.
    /// </summary>
    public static string Describe(HttpResponseMessage response)
    {
        return $"The host answered {(int)response.StatusCode} naming {Named(response.Headers.Location, response.RequestMessage?.RequestUri)}, and redirects aren't followed. Configure the client with the address that answers the call (for example the www address rather than the bare domain).";
    }

    private static string Named(Uri? location, Uri? requested)
    {
        if (location is null)
        {
            return "no location";
        }

        Uri resolved = location;
        if (!location.IsAbsoluteUri)
        {
            // A relative Location is resolved against the address asked, so a scheme-relative one (//other.test/p)
            // is named by the host it points at rather than described as a path on this host.
            if (requested is null || !requested.IsAbsoluteUri || !Uri.TryCreate(requested, location, out Uri? against)
                || Uri.Compare(against, requested, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return "a path on the host";
            }

            resolved = against;
        }

        // Scheme, host and port only: GetLeftPart(Authority) would keep any user:password@ the header carried.
        return $"'{resolved.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)}'";
    }
}
