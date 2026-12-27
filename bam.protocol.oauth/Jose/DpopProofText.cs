using System.Security.Cryptography;
using System.Text;
using Bam.Protocol.Accounts;

namespace Bam.Protocol;

/// <summary>
/// What a DPoP proof's signer and its verifier agree on (RFC 9449): the proof's <c>typ</c> and the <c>ath</c> it carries
/// for an access token. It lives with the signer in bam.protocol.oauth, so a phone app can make proofs without
/// bam.protocol (bam.protocol#346); <see cref="DpopProofVerifier"/> in bam.protocol uses the same values.
/// </summary>
public static class DpopProofText
{
    /// <summary>
    /// The <c>typ</c> header of a DPoP proof.
    /// </summary>
    public const string ProofType = "dpop+jwt";

    /// <summary>
    /// Gets the <c>ath</c> an access token's proofs must carry: base64url SHA-256 of the token's ASCII bytes.
    /// </summary>
    /// <param name="accessToken">The access token: printable ASCII, as RFC 6750's <c>b64token</c> is.</param>
    /// <returns>The hash.</returns>
    /// <exception cref="ArgumentException">The token holds a character outside printable ASCII, which ASCII encoding would
    /// turn into <c>?</c> and so give two tokens one hash.</exception>
    public static string AccessTokenHash(string accessToken)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        if (!IsPrintableAscii(accessToken))
        {
            throw new ArgumentException("An access token must be printable ASCII.", nameof(accessToken));
        }

        return AccountKeyText.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
    }

    /// <summary>
    /// Whether every character is printable ASCII (0x21 to 0x7E).
    /// </summary>
    /// <param name="value">The text to check.</param>
    /// <returns>True when every character is printable ASCII.</returns>
    public static bool IsPrintableAscii(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        foreach (char c in value)
        {
            if (c < '!' || c > '~')
            {
                return false;
            }
        }

        return true;
    }
}
