using System.Security.Cryptography;
using System.Text;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// The checks every sign-in makes on the authorization response that comes back to it (RFC 6749 section 4.1.2), whether
/// through a loopback listener (<see cref="LoopbackSignIn"/>) or an app link (<see cref="AppLinkSignIn"/>).
/// </summary>
internal static class AuthorizationReturn
{
    /// <summary>Whether the response carries the state the sign-in sent, compared in fixed time.</summary>
    /// <param name="query">The response's parameters.</param>
    /// <param name="state">The state the sign-in sent.</param>
    /// <returns>True when it does.</returns>
    public static bool StateMatches(IReadOnlyDictionary<string, string> query, string state)
    {
        return query.TryGetValue("state", out string? returned)
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(returned), Encoding.ASCII.GetBytes(state));
    }

    /// <summary>
    /// Reads the code from a response whose state has already matched: the issuer it names must be the one discovered
    /// (RFC 9207), and an error it carries is reported.
    /// </summary>
    /// <param name="query">The response's parameters.</param>
    /// <param name="server">The authorization server the sign-in went to.</param>
    /// <returns>The code.</returns>
    /// <exception cref="OauthClientException">Another issuer, a missing issuer the server said it always sends, an error, or no code.</exception>
    public static string Code(IReadOnlyDictionary<string, string> query, OauthServerProfile server)
    {
        // RFC 9207: the issuer named on the way back must be the one discovered, which stops a mix-up where another
        // server's code is sent here.  Checked before acting on anything else the response says.
        if (query.TryGetValue("iss", out string? iss))
        {
            if (!string.Equals(iss, server.Server.Issuer, StringComparison.Ordinal))
            {
                throw new OauthClientException($"The sign-in came back from issuer {ServerText.Printable(iss)}, not {ServerText.Printable(server.Server.Issuer)}, so it was refused.");
            }
        }
        else if (server.Server.AuthorizationResponseIssParameterSupported)
        {
            throw new OauthClientException($"The sign-in came back without naming its issuer, which {ServerText.Printable(server.Server.Issuer)} says it always does, so it was refused.");
        }

        if (query.TryGetValue("error", out string? error))
        {
            string description = query.TryGetValue("error_description", out string? text) ? ServerText.Printable(text).TrimEnd('.') : "no reason given";
            throw new OauthClientException($"The sign-in was refused ({ServerText.Printable(error)}): {description}.", null, ServerText.Printable(error));
        }

        if (!query.TryGetValue("code", out string? code) || string.IsNullOrEmpty(code))
        {
            throw new OauthClientException("The sign-in came back without a code.");
        }

        return code;
    }
}
