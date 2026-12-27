using System.Security.Cryptography;
using Bam.Protocol.Accounts;

namespace Bam.Protocol;

/// <summary>
/// The header and claims of a DPoP proof, shared by every <see cref="IDpopProofSigner"/> so an in-memory key and a
/// device key write the same proof (bam.protocol#344).
/// </summary>
internal static class DpopProofClaims
{
    /// <summary>Refuses a method or URI no server would accept a proof for.</summary>
    /// <param name="method">The request's method.</param>
    /// <param name="uri">The request's URI.</param>
    public static void Check(string method, Uri uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("A DPoP proof needs the request's absolute http or https URI.", nameof(uri));
        }
    }

    /// <summary>The proof's header: <c>typ</c>, <c>alg</c> and the public key.</summary>
    /// <param name="key">The public key.</param>
    /// <returns>The header members.</returns>
    public static Dictionary<string, object> Header(Jwk key)
    {
        Dictionary<string, object> jwk = new Dictionary<string, object>();
        foreach (KeyValuePair<string, string> member in key.ToMembers())
        {
            jwk[member.Key] = member.Value;
        }

        return new Dictionary<string, object> { ["typ"] = DpopProofText.ProofType, ["alg"] = Es256CompactJws.Algorithm, ["jwk"] = jwk };
    }

    /// <summary>The proof's claims: <c>htm</c>, <c>htu</c>, <c>iat</c>, a fresh <c>jti</c>, and <c>ath</c> and <c>nonce</c> when given.</summary>
    /// <param name="method">The request's method.</param>
    /// <param name="uri">The request's URI, already checked.</param>
    /// <param name="now">The time to stamp, in whole seconds.</param>
    /// <param name="accessToken">The access token, for <c>ath</c>.</param>
    /// <param name="nonce">The server's nonce.</param>
    /// <returns>The claims.</returns>
    public static Dictionary<string, object> Claims(string method, Uri uri, DateTimeOffset now, string? accessToken, string? nonce)
    {
        Dictionary<string, object> claims = new Dictionary<string, object>
        {
            ["htm"] = method,
            ["htu"] = Target(uri),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["jti"] = AccountKeyText.Base64Url(RandomNumberGenerator.GetBytes(16)),
        };
        if (accessToken is not null)
        {
            claims["ath"] = DpopProofText.AccessTokenHash(accessToken);
        }

        if (nonce is not null)
        {
            claims["nonce"] = nonce;
        }

        return claims;
    }

    /// <summary>
    /// The proof's <c>htu</c>: what <see cref="DpopProofVerifier"/> compares, with the host as a server reads it from the
    /// <c>Host</c> header (punycode for an internationalized name).  User info is cleared before the builder rebuilds the URI, since
    /// <see cref="UriBuilder"/> can't write a password without a user name (bam.protocol#322), and the components asked for leave it out
    /// besides, so a password in the URI never reaches the <c>DPoP</c> header.
    /// </summary>
    /// <param name="uri">The request's URI.</param>
    /// <returns>The <c>htu</c>.</returns>
    public static string Target(Uri uri)
    {
        UriBuilder ascii = new UriBuilder(uri) { Host = uri.IdnHost, UserName = string.Empty, Password = string.Empty };
        return ascii.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }
}
